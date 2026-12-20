using SharedConfig;
using TelegramMusicStatus.Config;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     The /reload pipeline: exactly one fresh snapshot is read, validated and published;
///     an invalid or corrupt file never reaches the live configuration (the previous
///     settings stay active). No provider credentials, no network, no timing dependencies.
/// </summary>
public class ConfigReloadTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public ConfigReloadTests()
    {
        this._directory = Path.Combine(Path.GetTempPath(), "tms-reload-tests-" + Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup.
        }
    }

    /// <summary>IConfig double that counts publishes, so "one snapshot" is observable.</summary>
    private sealed class CountingConfig : IConfig<MainConfig>
    {
        public CountingConfig(MainConfig initial)
        {
            this.Entries = initial;
        }

        public MainConfig Entries { get; private set; }

        public int PublishCount { get; private set; }

        public void Publish(MainConfig entries)
        {
            this.Entries = entries;
            this.PublishCount++;
        }
    }

    [Fact]
    public async Task ValidFile_PublishesExactlyOneFreshSnapshot()
    {
        var old = TestConfig.Basic();
        var target = new CountingConfig(old);
        await File.WriteAllTextAsync(this._path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 42, "WaitInterval": 90 },
              "PublishDelaySeconds": 5
            }
            """);

        var outcome = await ConfigReloadPipeline.ApplyAsync(new ConfigStore(this._path), target);

        Assert.True(outcome.Applied);
        Assert.Equal(1, target.PublishCount); // exactly one publish per reload
        Assert.Equal(42, target.Entries.Settings!.Interval);
        Assert.Equal(5, target.Entries.PublishDelaySeconds);
        Assert.NotSame(old, target.Entries); // a fresh immutable snapshot replaced the old
    }

    [Fact]
    public async Task InvalidValidation_KeepsOldSettings_NoPublish()
    {
        var old = TestConfig.Basic();
        var target = new CountingConfig(old);
        // Required Settings section missing → a fatal validation error, not a warning.
        await File.WriteAllTextAsync(this._path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" }
            }
            """);

        var outcome = await ConfigReloadPipeline.ApplyAsync(new ConfigStore(this._path), target);

        Assert.False(outcome.Applied);
        Assert.NotEmpty(outcome.Errors);
        Assert.Equal(0, target.PublishCount);
        Assert.Same(old, target.Entries); // live settings untouched
    }

    [Fact]
    public async Task CorruptJson_KeepsOldSettings_AndReportsError()
    {
        var old = TestConfig.Basic();
        var target = new CountingConfig(old);
        await File.WriteAllTextAsync(this._path, "{ not json at all");

        var outcome = await ConfigReloadPipeline.ApplyAsync(new ConfigStore(this._path), target);

        Assert.False(outcome.Applied);
        Assert.NotEmpty(outcome.Errors);
        Assert.Equal(0, target.PublishCount);
        Assert.Same(old, target.Entries);
    }

    [Fact]
    public async Task MissingFile_KeepsOldSettings()
    {
        var old = TestConfig.Basic();
        var target = new CountingConfig(old);

        var outcome = await ConfigReloadPipeline.ApplyAsync(new ConfigStore(this._path), target);

        Assert.False(outcome.Applied);
        Assert.Equal(0, target.PublishCount);
        Assert.Same(old, target.Entries);
    }

    [Fact]
    public async Task Warnings_AreReportedWithoutFailingTheReload()
    {
        var target = new CountingConfig(TestConfig.Basic());
        await File.WriteAllTextAsync(this._path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 30, "WaitInterval": 90 },
              "AllowNonAtomicConfigWrites": true
            }
            """);

        var outcome = await ConfigReloadPipeline.ApplyAsync(new ConfigStore(this._path), target);

        Assert.True(outcome.Applied);
        Assert.Contains(outcome.Warnings, w => w.Contains("AllowNonAtomicConfigWrites"));
        Assert.True(target.Entries.AllowNonAtomicConfigWrites); // live-applied
    }
}
