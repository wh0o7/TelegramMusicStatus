using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Fixes from the final branch review: a leftover templated status is recognised as the
///     app's own, SIGTERM takes the graceful shutdown path, and a failed /setbio no longer
///     leaves tracking silently paused. No network.
/// </summary>
public class ReviewFixesTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "tms-review-fixes-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this._directory)) Directory.Delete(this._directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private static MainConfig WithTemplates(string playing, string? paused = null, string? idle = null)
    {
        static string Json(string? v) => v is null ? "null" : System.Text.Json.JsonSerializer.Serialize(v);
        return TestConfig.Basic($$"""
            "BioTemplates": { "Playing": {{Json(playing)}}, "Paused": {{Json(paused)}}, "Idle": {{Json(idle)}} }
            """);
    }

    // --- 1. leftover status detection ----------------------------------------------------

    public static TheoryData<string, string?> RenderedTemplates => new()
    {
        { "{source_icon} {artist} — {title}", "Spotify" },
        { "{indicator} {title} ({album})", "LastFm" },
        { "Listening to {title} by {artist} on {source}", "YandexMusic" },
        { "⏸ {artist} - {title} [{duration}]", "Spotify" }
    };

    [Theory]
    [MemberData(nameof(RenderedTemplates))]
    public void EveryRenderedTemplate_IsRecognisedAsAppStatus(string template, string? source)
    {
        var config = WithTemplates(template);
        var tracks = new[]
        {
            new TrackInfo("Paper Boats", "Test Artist", "Harbor", TimeSpan.FromSeconds(185)),
            new TrackInfo("Paper Boats", null), // no artist, album or duration
            new TrackInfo(new string('t', 120), "Somebody With A Very Long Name", "Album") // cut at 70
        };

        foreach (var track in tracks)
        {
            var bio = BioFormatter.Format(template, track, new BioContext(source, "Now Playing:", null));
            Assert.True(AppStatusDetector.LooksLikeAppStatus(bio, config), $"not recognised: \"{bio}\"");
        }
    }

    [Theory]
    [InlineData("Now Playing: Paper Boats")] // legacy line without an artist
    [InlineData("Now Playing: Test Artist - Paper Boats")]
    public void LegacyStatus_IsRecognised_EvenWithoutArtist(string bio)
    {
        Assert.True(AppStatusDetector.LooksLikeAppStatus(bio, TestConfig.Basic()));
    }

    [Fact]
    public void LegacyStatus_CutAtTheLimit_IsRecognised()
    {
        var bio = Utils.FormatTrackInfo(new string('a', 80) + " - Title");

        Assert.EndsWith("...", bio);
        Assert.True(AppStatusDetector.LooksLikeAppStatus(bio, TestConfig.Basic()));
    }

    [Theory]
    [InlineData("Love music — and coffee")]
    [InlineData("I am listening to everything")]
    [InlineData("Paper Boats - Test Artist")]
    [InlineData("")]
    public void OrdinaryBios_AreNotTakenForAppStatus(string bio)
    {
        var config = WithTemplates("{source_icon} {artist} — {title}", "Listening to {title} by {artist}");

        Assert.False(AppStatusDetector.LooksLikeAppStatus(bio, config));
    }

    [Theory]
    [InlineData("{artist} - {title}", "Test Artist - Paper Boats")]
    [InlineData("{original_bio}", "my own words")]
    public void TemplatesWithoutFixedParts_NeverMatch(string template, string bio)
    {
        // Indistinguishable from a hand-written bio: never treat the user's text as ours.
        Assert.False(AppStatusDetector.LooksLikeAppStatus(bio, WithTemplates(template)));
    }

    [Fact]
    public async Task RestoreCapture_SkipsLeftoverTemplatedStatus()
    {
        Directory.CreateDirectory(this._directory);
        var telegram = new FakeTelegramStatusService { LiveBio = "🎧 Test Artist — Paper Boats" };
        var config = TestConfig.Basic("""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": 60 },
            "BioTemplates": { "Playing": "{source_icon} {artist} — {title}" }
            """);
        var restore = new RestoreBioService(telegram, new Config<MainConfig>(config),
            new AppState(new FakeTimeProvider()), Path.Combine(this._directory, "bio-state.json"));

        await restore.InitializeAsync();

        Assert.Null(restore.OriginalBioForTemplate); // not saved as the user's original
    }

    // --- 2. SIGTERM ------------------------------------------------------------------------

    [Fact]
    public void Sigterm_RequestsGracefulShutdown_SecondOneTerminates()
    {
        var host = new ApplicationHost();
        var first = new PosixSignalContext(PosixSignal.SIGTERM);

        host.OnTerminationSignal(first);

        Assert.True(first.Cancel); // the app ends itself after the shutdown work
        Assert.True(host.IsShutdownRequested);

        var second = new PosixSignalContext(PosixSignal.SIGTERM);
        host.OnTerminationSignal(second);
        Assert.False(second.Cancel); // already shutting down: let the runtime terminate
    }

    // --- 3. /setbio ------------------------------------------------------------------------

    [Fact]
    public async Task FailedSetBio_RestoresTracking()
    {
        var state = new AppState(new FakeTimeProvider());
        var telegram = new FakeTelegramStatusService { FailWrites = true };

        var result = await ApplicationHost.SetManualBioAsync(state, new BioPublisher(telegram), "hello");

        Assert.Equal(BioPublishResult.Failed, result);
        Assert.False(state.ManualPause); // tracking was running before — it keeps running
    }

    [Fact]
    public async Task FailedSetBio_WhilePaused_StaysPaused()
    {
        var state = new AppState(new FakeTimeProvider()) { ManualPause = true };
        var telegram = new FakeTelegramStatusService { FailWrites = true };

        await ApplicationHost.SetManualBioAsync(state, new BioPublisher(telegram), "hello");

        Assert.True(state.ManualPause);
    }

    [Fact]
    public async Task SuccessfulSetBio_PausesTracking()
    {
        var state = new AppState(new FakeTimeProvider());
        var telegram = new FakeTelegramStatusService();

        var result = await ApplicationHost.SetManualBioAsync(state, new BioPublisher(telegram), "hello");

        Assert.Equal(BioPublishResult.Updated, result);
        Assert.True(state.ManualPause);
        Assert.Equal(["hello"], telegram.Writes);
    }
}
