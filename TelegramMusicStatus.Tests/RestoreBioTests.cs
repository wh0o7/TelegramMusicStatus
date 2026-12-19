using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     RestoreBio: capture-before-first-publish, guarded restore, manual-change protection,
///     bounded attempts, account-bound state file — all with fakes, no network, no delays.
/// </summary>
public class RestoreBioTests : IDisposable
{
    private readonly string _directory;
    private readonly string _statePath;
    private readonly FakeTelegramStatusService _telegram = new();
    private readonly FakeTimeProvider _time = new();
    private readonly AppState _state;

    public RestoreBioTests()
    {
        this._directory = Path.Combine(Path.GetTempPath(), "tms-restore-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
        this._statePath = Path.Combine(this._directory, "bio-state.json");
        this._state = new AppState(this._time);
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

    private static MainConfig EnabledConfig(int idleSeconds = 60)
    {
        return TestConfig.Basic($$"""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": {{idleSeconds}} }
            """);
    }

    private RestoreBioService CreateService(MainConfig? config = null)
    {
        return new RestoreBioService(this._telegram, new Config<MainConfig>(config ?? EnabledConfig()),
            this._state, this._statePath);
    }

    private async Task<RestoreBioService> CreateInitializedAsync(MainConfig? config = null, string? liveBio = "my original bio")
    {
        this._telegram.LiveBio = liveBio;
        var service = this.CreateService(config);
        await service.InitializeAsync();
        return service;
    }

    [Fact]
    public async Task Initialize_CapturesOriginal_AndPersistsStateFile()
    {
        var service = await this.CreateInitializedAsync();

        Assert.Equal("my original bio", service.OriginalBioForTemplate);

        var state = JsonNode.Parse(await File.ReadAllTextAsync(this._statePath))!.AsObject();
        Assert.Equal("my original bio", state["OriginalBio"]!.GetValue<string>());
        Assert.Equal(777, state["AccountId"]!.GetValue<long>());
    }

    [Fact]
    public async Task Initialize_WhenDisabled_DoesNothingAtAll()
    {
        this._telegram.LiveBio = "my original bio";
        var service = this.CreateService(TestConfig.Basic()); // no RestoreBio section

        await service.InitializeAsync();

        Assert.False(service.Enabled);
        Assert.Equal(0, this._telegram.GetUserBioCalls);
        Assert.False(File.Exists(this._statePath)); // zero footprint when off
    }

    [Fact]
    public async Task Initialize_DoesNotCaptureLeftoverTrackStatus()
    {
        // A crashed previous run left a track status in the bio — never a valid "original".
        await this.CreateInitializedAsync(liveBio: "Now Playing: Song - Artist");

        Assert.False(File.Exists(this._statePath));
        var state = this.CreateService();
        Assert.Null(state.OriginalBioForTemplate);
    }

    [Fact]
    public async Task Restore_WritesOriginalOnlyAfterIdleWindow()
    {
        var service = await this.CreateInitializedAsync();

        // The app publishes a track status (live bio and last-set move together).
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        Assert.Equal(1, this._telegram.GetUserBioCalls); // capture only so far

        // Inside the window: no restore, and crucially no profile read.
        this._time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync());
        Assert.Equal(1, this._telegram.GetUserBioCalls);

        // Past the window: guarded restore of the original.
        this._time.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(RestoreOutcome.Done, await service.TryRestoreAsync());
        Assert.Equal("my original bio", this._telegram.LiveBio);
        Assert.Contains("my original bio", this._telegram.Writes);
    }

    [Fact]
    public async Task Restore_SkipsWhenUserChangedBioManually()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);

        // The user edits the bio outside the app.
        this._telegram.LiveBio = "my own new bio";
        this._time.Advance(TimeSpan.FromSeconds(90));

        Assert.Equal(RestoreOutcome.UserModified, await service.TryRestoreAsync());
        Assert.DoesNotContain("my original bio", this._telegram.Writes);

        // Subsequent attempts stay blocked without extra profile reads.
        var reads = this._telegram.GetUserBioCalls;
        Assert.Equal(RestoreOutcome.UserModified, await service.TryRestoreAsync());
        Assert.Equal(reads, this._telegram.GetUserBioCalls);
    }

    [Fact]
    public async Task Restore_UnknownLiveBio_AbortsWithoutWriting()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        this._telegram.LiveBio = null; // unreadable → unknown → abort
        this._time.Advance(TimeSpan.FromSeconds(90));

        Assert.Equal(RestoreOutcome.Unavailable, await service.TryRestoreAsync());
        Assert.DoesNotContain("my original bio", this._telegram.Writes);
    }

    [Fact]
    public async Task Restore_AttemptsAreBounded()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        this._time.Advance(TimeSpan.FromSeconds(90));

        this._telegram.FailWrites = true; // Telegram keeps failing (e.g. FLOOD_WAIT)
        var attemptsBefore = this._telegram.WriteAttempts;

        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync()); // attempt 1
        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync()); // attempt 2
        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync()); // attempt 3
        Assert.Equal(attemptsBefore + 3, this._telegram.WriteAttempts);

        // 4th call: no further attempts are made.
        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync());
        Assert.Equal(attemptsBefore + 3, this._telegram.WriteAttempts);
    }

    [Fact]
    public async Task Restore_AlreadyRestored_IsNoOpWithoutNetwork()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("my original bio", BioUpdateKind.Manual); // app "set" equals original
        var readsAfterSetup = this._telegram.GetUserBioCalls;

        Assert.Equal(RestoreOutcome.AlreadyDone, await service.TryRestoreAsync());
        Assert.Equal(readsAfterSetup, this._telegram.GetUserBioCalls); // no profile read
    }

    [Fact]
    public async Task Restore_OnPause_IgnoresIdleWindow()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        this._time.Advance(TimeSpan.FromSeconds(5)); // far from the 60s window

        Assert.Equal(RestoreOutcome.Done, await service.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal("my original bio", this._telegram.LiveBio);
    }

    [Fact]
    public async Task StateFile_BelongsToOtherAccount_IsNeverTouched()
    {
        var foreignState = """
            { "AccountId": 999, "OriginalBio": "foreign original", "LastSet": "foreign set" }
            """;
        await File.WriteAllTextAsync(this._statePath, foreignState);

        this._telegram.LiveBio = "my current bio";
        var service = this.CreateService();
        await service.InitializeAsync();

        // The foreign file is not overwritten and not trusted.
        Assert.Equal(foreignState, await File.ReadAllTextAsync(this._statePath));
        Assert.Equal(RestoreOutcome.Unavailable, await service.TryRestoreAsync());
    }

    [Fact]
    public async Task StateFile_ContainsOnlyDocumentedNonSecretKeys()
    {
        await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);

        var state = JsonNode.Parse(await File.ReadAllTextAsync(this._statePath))!.AsObject();
        var allowed = new[] { "AccountId", "OriginalBio", "LastSet", "LastPlayingAt" };
        foreach (var key in state.Select(kvp => kvp.Key))
            Assert.Contains(key, allowed);

        // No config-like secrets may leak into the state file.
        var text = await File.ReadAllTextAsync(this._statePath);
        Assert.DoesNotContain("Token", text);
        Assert.DoesNotContain("ApiHash", text);
        Assert.DoesNotContain("Password", text);
    }

    [Fact]
    public async Task NotePlaying_ResetsAttempts_AndUpdatesIdleClock()
    {
        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        this._time.Advance(TimeSpan.FromSeconds(90));

        this._telegram.FailWrites = true;
        await service.TryRestoreAsync(); // attempt 1
        await service.TryRestoreAsync(); // attempt 2
        await service.TryRestoreAsync(); // attempt 3 — budget spent

        // A new track plays: attempts reset and the idle window restarts.
        this._telegram.FailWrites = false;
        service.NotePlaying();
        this._time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(RestoreOutcome.NotDue, await service.TryRestoreAsync()); // window restarted
        Assert.Equal(RestoreOutcome.Done, await service.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal("my original bio", this._telegram.LiveBio);
    }

    [Fact]
    public async Task Restore_EmptyOriginal_IsValidAndRestored()
    {
        // An empty Telegram "about" is a legitimate original bio — never treated as missing.
        this._telegram.LiveBio = "";
        var service = this.CreateService();
        await service.InitializeAsync();

        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);
        Assert.Equal(RestoreOutcome.Done, await service.TryRestoreAsync(ignoreIdleWindow: true));

        Assert.Equal("", this._telegram.LiveBio); // restored to empty, not skipped
        Assert.Contains("", this._telegram.Writes);
        var state = JsonNode.Parse(await File.ReadAllTextAsync(this._statePath))!.AsObject();
        Assert.Equal("", state["OriginalBio"]!.GetValue<string>());
    }

    [Fact]
    public async Task Initialize_AfterCrash_RestoresOriginalWhenGuardPasses()
    {
        // First run publishes a track status and "crashes" (state file stays on disk).
        var firstRun = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);

        // Restart with the leftover track status still live: the idle window has passed,
        // the guard passes (live == persisted last-set), so the original is restored.
        this._time.Advance(TimeSpan.FromSeconds(90));
        this._telegram.LiveBio = "Now Playing: Artist - Title";
        var secondRun = this.CreateService();
        await secondRun.InitializeAsync();

        Assert.Equal("my original bio", this._telegram.LiveBio);
        Assert.Equal(RestoreOutcome.AlreadyDone, await secondRun.TryRestoreAsync()); // no second write
    }

    [Fact]
    public async Task StateFileWriteError_NeverCausesRepublishLoop()
    {
        if (OperatingSystem.IsWindows()) return; // directory modes are a POSIX concept

        var service = await this.CreateInitializedAsync();
        await this._telegram.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Manual);

        // Break persistence: the state directory becomes read-only.
        var stateDir = Path.GetDirectoryName(this._statePath)!;
        var originalMode = File.GetUnixFileMode(stateDir);
        File.SetUnixFileMode(stateDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // A new track publication cannot persist LastSet — in-memory state still works
            // and the failure is contained (no exception reaches the caller).
            await this._telegram.ChangeUserBioAsync("Now Playing: Other - Track", BioUpdateKind.Manual);

            Assert.Equal(RestoreOutcome.Done, await service.TryRestoreAsync(ignoreIdleWindow: true));
            var writesAfterRestore = this._telegram.Writes.Count;

            // The state write failed, but that must never trigger a re-publish loop:
            // the next evaluation is a no-op without touching Telegram.
            Assert.Equal(RestoreOutcome.AlreadyDone, await service.TryRestoreAsync(ignoreIdleWindow: true));
            Assert.Equal(writesAfterRestore, this._telegram.Writes.Count);
            Assert.Equal("my original bio", this._telegram.LiveBio);
        }
        finally
        {
            File.SetUnixFileMode(stateDir, originalMode);
        }
    }
}
