using System.Text.Json.Nodes;
using SharedConfig;
using TelegramMusicStatus.Config;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     ConfigStore: the shared read/patch pipeline used by both projects. Covers preservation
///     of unknown sections, concurrency, cancellation, corrupt-file safety and file modes.
/// </summary>
public class ConfigStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public ConfigStoreTests()
    {
        this._directory = Path.Combine(Path.GetTempPath(), "tms-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
        this._path = Path.Combine(this._directory, "config.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this._directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp directory.
        }
    }

    [Fact]
    public async Task Patch_UpdatesTargetKey_AndPreservesEverythingElse()
    {
        await File.WriteAllTextAsync(this._path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1", "MfaPassword": "pw" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 30, "WaitInterval": 90 },
              "LastFmApi": { "ApiKey": "k", "Username": "u" },
              "PlayingIndicator": "🎵 ",
              "FutureSection": { "SomeNewKey": 42 }
            }
            """);

        var store = new ConfigStore(this._path);
        await store.PatchAsync(config =>
        {
            if (config["Settings"] is not JsonObject settings)
            {
                settings = new JsonObject();
                config["Settings"] = settings;
            }

            settings["Interval"] = 60;
        });

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(this._path))!.AsObject();
        Assert.Equal(60, saved["Settings"]!["Interval"]!.GetValue<int>());
        Assert.Equal("pw", saved["TelegramAccount"]!["MfaPassword"]!.GetValue<string>());
        Assert.Equal("k", saved["LastFmApi"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("🎵 ", saved["PlayingIndicator"]!.GetValue<string>());
        // Keys the typed model does not even know about must survive.
        Assert.Equal(42, saved["FutureSection"]!["SomeNewKey"]!.GetValue<int>());
    }

    [Fact]
    public async Task Patch_CreatesMissingTopLevelAndNestedObjects()
    {
        var store = new ConfigStore(this._path);
        await store.PatchAsync(config => config["Bot"] = new JsonObject { ["ChatId"] = 12345L });

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(this._path))!.AsObject();
        Assert.Equal(12345, saved["Bot"]!["ChatId"]!.GetValue<long>());
    }

    [Fact]
    public async Task ReadAsync_MissingFile_ReturnsEmptyObject()
    {
        Assert.False(File.Exists(this._path));
        var doc = await new ConfigStore(this._path).ReadAsync();
        Assert.NotNull(doc);
        Assert.Empty(doc);
        Assert.False(File.Exists(this._path)); // reading never creates the file
    }

    [Fact]
    public async Task ReadAsync_ExistingFile_ParsesValues()
    {
        await File.WriteAllTextAsync(this._path, """
            {
              "SpotifyApp": { "ClientId": "id-1", "ClientSecret": "sec-1" },
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" }
            }
            """);

        var doc = await new ConfigStore(this._path).ReadAsync();
        Assert.Equal("id-1", doc["SpotifyApp"]!["ClientId"]!.GetValue<string>());
        Assert.Equal("sec-1", doc["SpotifyApp"]!["ClientSecret"]!.GetValue<string>());
    }

    [Fact]
    public async Task Patch_ConcurrentPatchesFromTwoInstances_LoseNothing()
    {
        // Two store instances model two processes hammering the same file: the
        // cross-process lock + read-modify-write must keep every change.
        var storeA = new ConfigStore(this._path);
        var storeB = new ConfigStore(this._path);

        var tasks = new List<Task>();
        for (var i = 0; i < 10; i++)
        {
            // Per-iteration copies: a for-loop variable is a single captured storage,
            // so the closure must not read the loop variable itself.
            var key = $"Key{i}";
            var value = i;
            var target = i % 2 == 0 ? storeA : storeB;
            tasks.Add(target.PatchAsync(config => config[key] = value));
        }

        await Task.WhenAll(tasks);

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(this._path))!.AsObject();
        Assert.Equal(10, saved.Count);
        for (var i = 0; i < 10; i++)
            Assert.Equal(i, saved[$"Key{i}"]!.GetValue<int>());
    }

    [Fact]
    public async Task Patch_WhenCallbackThrows_FileUnchanged()
    {
        var original = """{ "Settings": { "Interval": 30 } }""";
        await File.WriteAllTextAsync(this._path, original);

        var store = new ConfigStore(this._path);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PatchAsync(_ => throw new InvalidOperationException("boom")));

        Assert.Equal(original, await File.ReadAllTextAsync(this._path));
    }

    [Fact]
    public async Task ReadAsync_CorruptJson_Throws_AndPatchNeverOverwritesIt()
    {
        var corrupt = "{ this is not json";
        await File.WriteAllTextAsync(this._path, corrupt);

        var store = new ConfigStore(this._path);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => store.ReadAsync());
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
            store.PatchAsync(config => config["X"] = 1));

        // A corrupt file must never be replaced by an empty/default document.
        Assert.Equal(corrupt, await File.ReadAllTextAsync(this._path));
    }

    [Fact]
    public async Task Patch_WithCanceledToken_Throws_AndDoesNotBlockLaterPatches()
    {
        var store = new ConfigStore(this._path);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.PatchAsync(config => config["X"] = 1, cts.Token));

        // The gate must not be left held by the canceled attempt.
        await store.PatchAsync(config => config["Y"] = 2);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(this._path))!.AsObject();
        Assert.Equal(2, saved["Y"]!.GetValue<int>());
    }

    [Fact]
    public async Task Patch_PreservesUnixFileMode()
    {
        if (OperatingSystem.IsWindows()) return;

        await File.WriteAllTextAsync(this._path, "{}");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600 — secrets stay private
        File.SetUnixFileMode(this._path, mode);

        await new ConfigStore(this._path).PatchAsync(config => config["X"] = 1);

        Assert.Equal(mode, File.GetUnixFileMode(this._path));
    }

    [Fact]
    public async Task Patch_LeavesNoTempFilesBehind()
    {
        await File.WriteAllTextAsync(this._path, "{}");
        await new ConfigStore(this._path).PatchAsync(config => config["X"] = 1);

        var leftovers = Directory.GetFiles(this._directory, "*.tmp");
        Assert.Empty(leftovers);
    }

    [Fact]
    public async Task ReadTypedAsync_OldConfigWithoutNewSections_Deserializes()
    {
        // A pre-upgrade config: no Bot, no BioTemplates, no RestoreBio, no PublishDelaySeconds.
        await File.WriteAllTextAsync(this._path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 30, "WaitInterval": 90 }
            }
            """);

        var typed = await new ConfigStore(this._path).ReadTypedAsync<MainConfig>();

        Assert.NotNull(typed);
        Assert.Null(typed!.Bot);
        Assert.Null(typed.BioTemplates);
        Assert.Null(typed.RestoreBio);
        Assert.Equal(0, typed.PublishDelaySeconds);
        Assert.False(typed.AllowNonAtomicConfigWrites); // opt-in, default off
        Assert.Equal(30, typed.Settings!.Interval);
    }

    [Fact]
    public async Task Patch_NewFile_IsCreatedWith0600()
    {
        if (OperatingSystem.IsWindows()) return;

        var store = new ConfigStore(this._path); // file does not exist yet
        await store.PatchAsync(config => config["Secret"] = "value");

        var mode = File.GetUnixFileMode(this._path);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode); // no group/other bits
        var foreignBits = (int)(mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                                       UnixFileMode.OtherRead | UnixFileMode.OtherWrite));
        Assert.Equal(0, foreignBits);
    }

    [Fact]
    public async Task Patch_KeepsPersistentLockFile_NoDeleteOnClose()
    {
        // The .lock file must persist after the patch: deleting it (DeleteOnClose) would
        // race another process that just opened the same path.
        await new ConfigStore(this._path).PatchAsync(config => config["X"] = 1);

        Assert.True(File.Exists(this._path + ".lock"));
        Assert.Empty(Directory.GetFiles(this._directory, "*.tmp"));
    }

    [Fact]
    public async Task Patch_AtomicFallbackDisabled_ThrowsAndKeepsTargetUntouched()
    {
        // Force the atomic rename to fail: the target is a directory, not a file.
        var dirTarget = Path.Combine(this._directory, "config-as-dir");
        Directory.CreateDirectory(dirTarget);
        var store = new ConfigStore(dirTarget) { AllowInPlaceFallback = false };

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            store.PatchAsync(config => config["X"] = 1));

        Assert.Contains("AllowNonAtomicConfigWrites", ex.Message);
        Assert.True(Directory.Exists(dirTarget)); // original target untouched
        // Temp files are "<name>.<guid>.tmp" next to the target: none may be left behind.
        Assert.Empty(Directory.GetFiles(this._directory, "*.tmp"));
    }

    [Fact]
    public async Task Patch_CorruptExistingFile_IsNeverReplaced()
    {
        // Belt and braces: a corrupt config must survive even with the fallback flag on.
        await File.WriteAllTextAsync(this._path, "{ not json");
        var store = new ConfigStore(this._path) { AllowInPlaceFallback = true };

        await Assert.ThrowsAnyAsync<Exception>(() => store.PatchAsync(config => config["X"] = 1));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(this._path));
    }
}
