using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharedConfig;

/// <summary>
///     Centralised, safe access to the JSON config file: a single read/patch pipeline with
///     an in-process <see cref="SemaphoreSlim" /> gate and a cross-process file lock
///     (<c>&lt;file&gt;.lock</c> with <c>FileShare.None</c>). Writes are atomic: the document
///     is fully serialised to a temp file in the same directory and then renamed over the
///     original, so a failure (serialisation, I/O, cancellation) never leaves a truncated
///     or empty file behind.
///     Used by both the main application and SpotifyBearerTokenGetter via a shared compile
///     link (no duplicated logic).
/// </summary>
public sealed class ConfigStore
{
    private static readonly TimeSpan CrossLockTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CrossLockRetryDelay = TimeSpan.FromMilliseconds(50);
    private const int MoveAttempts = 5;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public ConfigStore(string filePath)
    {
        this.FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    /// <summary>Path of the config file this store manages.</summary>
    public string FilePath { get; }

    /// <summary>
    ///     Opt-in for the legacy in-place write fallback (used when the atomic rename fails
    ///     with an <see cref="IOException" /> — typical for single-file Docker bind mounts).
    ///     Disabled by default: the original config is then left untouched and the thrown
    ///     error explains the migration. Deliberately NOT inferred from the environment —
    ///     the user chooses it in config.json (<c>AllowNonAtomicConfigWrites</c>).
    /// </summary>
    public bool AllowInPlaceFallback { get; set; }

    /// <summary>
    ///     Reads the config as a <see cref="JsonObject" />. A missing or blank file yields an
    ///     empty object (first run); a syntactically invalid file throws — corrupt content is
    ///     never silently replaced with an empty document.
    /// </summary>
    public async Task<JsonObject> ReadAsync(CancellationToken ct = default)
    {
        await this._gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await this.ReadUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    /// <summary>
    ///     Deserializes the config to <typeparamref name="T" />. Throws on a corrupt file —
    ///     callers must treat that as a hard error and keep the previous in-memory settings.
    /// </summary>
    public async Task<T?> ReadTypedAsync<T>(CancellationToken ct = default)
    {
        var doc = await this.ReadAsync(ct).ConfigureAwait(false);
        return doc.Deserialize<T>();
    }

    /// <summary>
    ///     Applies <paramref name="patch" /> to a freshly read document and persists it
    ///     atomically. The whole read-modify-write sequence runs under the in-process gate and
    ///     the cross-process lock, so concurrent patches (threads or processes) never lose each
    ///     other's changes. If reading, patching or writing throws, the original file is left
    ///     untouched.
    /// </summary>
    public async Task PatchAsync(Action<JsonObject> patch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);

        await this._gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var crossLock = await this.AcquireCrossProcessLockAsync(ct).ConfigureAwait(false);

            // Read fresh inside the lock: another process may have just written the file.
            var doc = await this.ReadUnlockedAsync(ct).ConfigureAwait(false);

            // A patch callback that throws aborts before any write — the file stays intact.
            patch(doc);

            await this.WriteAtomicAsync(doc, ct).ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    private async Task<JsonObject> ReadUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(this.FilePath))
            return new JsonObject();

        var text = await File.ReadAllTextAsync(this.FilePath, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
            return new JsonObject();

        var node = JsonNode.Parse(text); // throws JsonException on corrupt content
        return node as JsonObject ?? throw new JsonException("Config root must be a JSON object.");
    }

    private async Task WriteAtomicAsync(JsonObject doc, CancellationToken ct)
    {
        // Serialise before touching the file so a serialisation failure can never truncate it.
        var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        var fullPath = Path.GetFullPath(this.FilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            directory = ".";

        var tempPath = Path.Combine(directory,
            Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        // Existing config keeps its permissions; a NEW file gets 0600 — never a
        // world-readable default. The mode is applied right after the temp file is
        // created and before its content is written, so secrets never sit world-readable,
        // not even for a moment.
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                mode = File.Exists(fullPath)
                    ? File.GetUnixFileMode(fullPath)
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            catch (IOException)
            {
                // Filesystem without mode support — ignore, but never fail the write.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        try
        {
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous
            };
            // Create the temp file with the restrictive mode from the very first syscall
            // (the umask can only remove bits), then pin the exact mode below.
            if (mode is { } createMode && !OperatingSystem.IsWindows())
                streamOptions.UnixCreateMode = createMode;

            await using (var tempStream = new FileStream(tempPath, streamOptions))
            {
                if (mode is { } m && !OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(tempPath, m);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                await tempStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
            }

            try
            {
                // Atomic replace on the same filesystem (covers normal files and most mounts).
                await MoveWithRetryAsync(tempPath, fullPath, ct).ConfigureAwait(false);
            }
            catch (Exception moveFailure) when (moveFailure is IOException or UnauthorizedAccessException)
            {
                // Windows reports move-onto-a-directory as UnauthorizedAccessException;
                // both mean "cannot atomically replace here" and follow the same policy.
                // Cross-device rename (e.g. some single-file Docker bind mounts of a directory
                // that does not survive rename) is not atomic. Without an explicit opt-in the
                // original file stays untouched and the error explains the migration; the
                // opt-in restores the legacy in-place overwrite (documented trade-off).
                if (!this.AllowInPlaceFallback)
                    throw new IOException(
                        "Atomic config replace failed and the in-place fallback is disabled " +
                        "(AllowNonAtomicConfigWrites=false). The original config.json was NOT modified. " +
                        "On Docker, mount the config DIRECTORY instead of the single file, or set " +
                        "\"AllowNonAtomicConfigWrites\": true in config.json to restore the legacy " +
                        "in-place overwrite (see README, 'Config write modes'). " +
                        $"Underlying error: {moveFailure.Message}", moveFailure);

                Console.WriteLine(
                    "[ConfigStore] WARNING: atomic config replace is not available on this filesystem " +
                    $"({moveFailure.GetType().Name}); AllowNonAtomicConfigWrites=true — falling back to a " +
                    "non-atomic in-place write (a concurrent writer may lose its change).");
                await File.WriteAllTextAsync(fullPath, json, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Remove the temp file if the move did not consume it (failure or fallback path):
            // it is a full copy of the config, secrets included, and must never pile up.
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    ///     <c>File.Move(overwrite)</c> with a short retry: on Windows a concurrent reader
    ///     (another process reading config.json without FILE_SHARE_DELETE) makes the replace
    ///     fail transiently with a sharing violation. Persistent failures still surface and
    ///     follow the caller's fallback policy.
    /// </summary>
    private static async Task MoveWithRetryAsync(string source, string destination, CancellationToken ct)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < MoveAttempts && OperatingSystem.IsWindows() &&
                                       ex is IOException or UnauthorizedAccessException &&
                                       !Directory.Exists(destination))
            {
                await Task.Delay(CrossLockRetryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<FileStream> AcquireCrossProcessLockAsync(CancellationToken ct)
    {
        var lockPath = this.FilePath + ".lock";
        var deadline = TimeProvider.System.GetUtcNow() + CrossLockTimeout;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // FileShare.None => exclusive access; on unix .NET maps this to flock, which
                // conflicts between separate opens even inside one process. The open HANDLE
                // is the lock and the OS releases it on any process end, so a crash can
                // never block a later run. The .lock file itself intentionally persists: it
                // is never deleted by us (deleting would race another process that just
                // opened the same path) and is ignored by git/docker/release packaging.
                // There is no stale-by-age detection on purpose: only an open handle locks.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1);
            }
            catch (IOException) when (TimeProvider.System.GetUtcNow() < deadline)
            {
                await Task.Delay(CrossLockRetryDelay, ct).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new TimeoutException(
                    $"Could not acquire the config lock '{lockPath}' within {CrossLockTimeout.TotalSeconds:0}s — " +
                    "another process may be writing the config right now.", ex);
            }
        }
    }
}
