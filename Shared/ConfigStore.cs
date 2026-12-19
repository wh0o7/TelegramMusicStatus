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

    private readonly SemaphoreSlim _gate = new(1, 1);

    public ConfigStore(string filePath)
    {
        this.FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    /// <summary>Path of the config file this store manages.</summary>
    public string FilePath { get; }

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
        var wroteInPlace = false;

        try
        {
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);

            // Preserve the original unix permissions instead of resetting them to defaults.
            if (!OperatingSystem.IsWindows() && File.Exists(fullPath))
            {
                try
                {
                    File.SetUnixFileMode(tempPath, File.GetUnixFileMode(fullPath));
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
                // Atomic replace on the same filesystem (covers normal files and most mounts).
                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch (IOException moveFailure)
            {
                // Cross-device rename (e.g. some single-file Docker bind mounts of a directory
                // that does not survive rename) is not atomic. Fall back to an in-place write
                // and say so loudly — silent unsafe fallback is not acceptable.
                Console.WriteLine(
                    "[ConfigStore] WARNING: atomic config replace is not available on this filesystem " +
                    $"({moveFailure.GetType().Name}); falling back to a non-atomic in-place write. " +
                    "On Docker, bind-mount the config as a directory volume to keep atomic writes.");
                wroteInPlace = true;
                await File.WriteAllTextAsync(fullPath, json, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Remove the temp file if the move did not consume it (failure or fallback path).
            try
            {
                if (!wroteInPlace && File.Exists(tempPath))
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
                // conflicts between separate opens even inside one process.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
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
