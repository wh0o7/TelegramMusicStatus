using Microsoft.Extensions.Time.Testing;
using SharedConfig;
using TL;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Regressions for the defects found in the full branch review (code-only, no tokens);
///     each test pins the corrected behaviour of one finding.
/// </summary>
public class ReviewRegressionTests : IDisposable
{
    private readonly FakeBioClient _bio = new();
    private readonly FakeTimeProvider _time = new();
    private readonly AppState _state;
    private readonly string _directory;

    public ReviewRegressionTests()
    {
        this._state = new AppState(this._time);
        this._directory = Path.Combine(Path.GetTempPath(), "tms-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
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

    private TelegramStatusService Service(MainConfig? config = null)
    {
        return new TelegramStatusService(new Config<MainConfig>(config ?? TestConfig.Basic()), this._state,
            new ConfigStore(Path.Combine(this._directory, "config.json")), botNotifier: null, bioClient: this._bio);
    }

    private static TrackInfo Track(string id, string title = "Title")
    {
        return new TrackInfo(title, "Artist", null, null, id);
    }

    // --- FLOOD_WAIT duration ------------------------------------------------------

    [Fact]
    public void FloodWait_DurationComesFromRpcExceptionX()
    {
        // WTelegramClient reports "FLOOD_WAIT_X" with the seconds in X — the old parser
        // always fell back to 60s, so a 1-hour ban was retried after a minute.
        Assert.Equal(3600, TelegramStatusService.ExtractWaitTime(new RpcException(420, "FLOOD_WAIT_X", 3600)));
        Assert.Equal(60, TelegramStatusService.ExtractWaitTime(new RpcException(420, "FLOOD_WAIT_X")));
    }

    // --- default bio ---------------------------------------------------------------

    [Fact]
    public async Task DuplicateDefaultBios_EqualToCurrent_NeverBlankTheBio()
    {
        var service = this.Service(TestConfig.Basic("""
            "UserBio": [ "A", "A" ]
            """));
        Assert.Equal(BioPublishResult.Updated, await service.ChangeUserBioAsync("A", BioUpdateKind.Manual));

        Assert.Equal(BioPublishResult.Unchanged, await service.SetUserDefaultBioAsync(BioUpdateKind.Automatic));
        Assert.Equal(["A"], this._bio.Writes); // no empty bio written
    }

    // --- polling: provider health and the publish delay -------------------------------

    private TasksService Tasks(MainConfig config, FakeMusicService spotify, FakeMusicService lastFm)
    {
        return new TasksService(new Config<MainConfig>(config), this._state, new BioPublisher(this.Service(config)),
            spotifyService: spotify, lastFmService: lastFm);
    }

    [Fact]
    public async Task FailingHigherPrioritySource_DoesNotBlockDelayedPublication()
    {
        var config = TestConfig.Basic("""
            "PublishDelaySeconds": 20
            """);
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(config, spotify, lastFm);

        for (var i = 0; i < 4; i++)
        {
            spotify.Enqueue(TrackStatus.Error);
            lastFm.Enqueue(TrackStatus.Playing(Track("t1")));
            await tasks.UpdateStatusAsync();
            this._time.Advance(TimeSpan.FromSeconds(10));
        }

        // Last.fm saw the same track continuously for 30s ≥ 20s: it is published even though
        // Spotify errored every round (it used to reset the window each tick).
        Assert.Equal(["Now Playing: Artist - Title"], this._bio.Writes);
    }

    [Fact]
    public async Task PersistentlyFailingSource_StopsVetoingAConfirmedStop()
    {
        // Default idle window: 300s. Polls every 60s → the 6th failing poll is 300s in.
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(TestConfig.Basic(), spotify, lastFm);

        for (var i = 0; i < 5; i++)
        {
            spotify.Enqueue(TrackStatus.Error);
            lastFm.Enqueue(TrackStatus.Nothing);
            Assert.False((await tasks.UpdateStatusAsync()).AnyConfirmed); // still "unknown"
            this._time.Advance(TimeSpan.FromSeconds(60));
        }

        spotify.Enqueue(TrackStatus.Error);
        lastFm.Enqueue(TrackStatus.Nothing);
        Assert.Equal(new PollResult(false, true), await tasks.UpdateStatusAsync());

        // Recovery resets the counter: the next error vetoes again.
        spotify.Enqueue(TrackStatus.Nothing);
        lastFm.Enqueue(TrackStatus.Nothing);
        Assert.True((await tasks.UpdateStatusAsync()).AnyConfirmed);
        spotify.Enqueue(TrackStatus.Error);
        lastFm.Enqueue(TrackStatus.Nothing);
        Assert.False((await tasks.UpdateStatusAsync()).AnyConfirmed);
    }

    [Fact]
    public async Task ErrorStreak_IsNotContinuedAcrossRoundsWhereTheSourceWasNotPolled()
    {
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(TestConfig.Basic(), spotify, lastFm);

        for (var i = 0; i < 4; i++)
        {
            spotify.Enqueue(TrackStatus.Nothing);
            lastFm.Enqueue(TrackStatus.Error);
            await tasks.UpdateStatusAsync();
        }

        // Spotify plays for an hour: Last.fm is not polled at all.
        spotify.Enqueue(TrackStatus.Playing(Track("t1")));
        await tasks.UpdateStatusAsync();
        this._time.Advance(TimeSpan.FromHours(1));

        // One fresh Last.fm error after the stop is "unknown", not an unhealthy provider.
        spotify.Enqueue(TrackStatus.Nothing);
        lastFm.Enqueue(TrackStatus.Error);
        Assert.False((await tasks.UpdateStatusAsync()).AnyConfirmed);
    }

    [Fact]
    public async Task ManyQuickErrors_OfThePlayingSource_AreNotAStop()
    {
        // An outage or an ad break of the only playing source: many failed polls, but for
        // less than the idle window — never a confirmed stop (no restore, no prompt).
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(TestConfig.Basic(), spotify, lastFm);

        for (var i = 0; i < TasksService.UnhealthyAfterErrors * 3; i++)
        {
            spotify.Enqueue(TrackStatus.Error);
            lastFm.Enqueue(TrackStatus.Nothing);
            Assert.False((await tasks.UpdateStatusAsync()).AnyConfirmed);
            this._time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AllSourcesFailing_IsNeverAConfirmedStop_EvenWhenUnhealthy()
    {
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(TestConfig.Basic(), spotify, lastFm);

        for (var i = 0; i < TasksService.UnhealthyAfterErrors + 2; i++)
        {
            spotify.Enqueue(TrackStatus.Error);
            lastFm.EnqueueThrow("boom");
            Assert.Equal(new PollResult(false, false), await tasks.UpdateStatusAsync());
            this._time.Advance(TimeSpan.FromSeconds(120));
        }
    }

    [Fact]
    public async Task PlayingPoll_RecordsLastPlayedForTheCurrentCard()
    {
        var spotify = new FakeMusicService();
        var lastFm = new FakeMusicService();
        var tasks = this.Tasks(TestConfig.Basic(), spotify, lastFm);
        spotify.Enqueue(TrackStatus.Nothing);
        lastFm.Enqueue(TrackStatus.Playing(Track("t9", "Song")));

        await tasks.UpdateStatusAsync();

        Assert.Equal(new PlayedTrack(Track("t9", "Song"), "LastFm"), this._state.LastPlayed);
    }

    // --- templates vs default bio -------------------------------------------------------

    [Theory]
    [InlineData(BioPublishResult.Updated, true)]
    [InlineData(BioPublishResult.Unchanged, true)] // used to fall through → bio flip-flop
    [InlineData(BioPublishResult.RateLimited, true)]
    [InlineData(BioPublishResult.Superseded, true)]
    [InlineData(BioPublishResult.Failed, false)]
    public void TemplateResult_StopsDefaultBioFallback(BioPublishResult result, bool handled)
    {
        Assert.Equal(handled, ApplicationHost.IsTemplateHandled(result));
    }

    // --- restore: unauthenticated start ------------------------------------------------

    [Fact]
    public async Task Restore_UnauthenticatedAtStartup_CapturesAfterLogin()
    {
        var service = this.Service();
        var restore = new RestoreBioService(service, new Config<MainConfig>(TestConfig.Basic("""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": 60 }
            """)), this._state, Path.Combine(this._directory, "bio-state.json"));
        this._bio.Live = "my original bio";
        this._bio.UserId = 0;
        // The production adapter refuses to read while not authenticated.
        this._bio.OnGet = () => throw new InvalidOperationException("not authenticated");

        await restore.InitializeAsync(); // must not give up for the whole session
        Assert.Null(restore.OriginalBioForTemplate);
        Assert.False(File.Exists(Path.Combine(this._directory, "bio-state.json")));

        // Login succeeds later: the next evaluation captures the original.
        this._bio.UserId = 777;
        this._bio.OnGet = null;
        await restore.TryRestoreAsync();
        Assert.Equal("my original bio", restore.OriginalBioForTemplate);
    }

    private RestoreBioService Restore(TelegramStatusService service)
    {
        return new RestoreBioService(service, new Config<MainConfig>(TestConfig.Basic("""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": 60 }
            """)), this._state, Path.Combine(this._directory, "bio-state.json"));
    }

    [Fact]
    public async Task Restore_LateStateLoad_KeepsThisSessionsLastWrite()
    {
        await File.WriteAllTextAsync(Path.Combine(this._directory, "bio-state.json"),
            """{ "AccountId": 777, "OriginalBio": "orig", "LastSet": "old status" }""");
        var service = this.Service();
        var restore = this.Restore(service);
        this._bio.UserId = 0; // not logged in at startup: state loading is deferred
        this._bio.OnGet = () => throw new InvalidOperationException("not authenticated");
        await restore.InitializeAsync();

        // Login, then the first track write: the deferred load happens inside this write.
        this._bio.UserId = 777;
        this._bio.OnGet = null;
        Assert.Equal(BioPublishResult.Updated,
            await service.ChangeUserBioAsync("Now Playing: X - Y", BioUpdateKind.Automatic));

        // The guard compares against THIS write, not the stale "old status" from the file.
        Assert.Equal(RestoreOutcome.Done, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal("orig", this._bio.Live);
    }

    [Fact]
    public async Task Restore_LateCapture_NeverTakesTheAppsOwnStatusAsOriginal()
    {
        var service = this.Service();
        var restore = this.Restore(service);
        this._bio.UserId = 0;
        this._bio.OnGet = () => throw new InvalidOperationException("not authenticated");
        await restore.InitializeAsync();

        // Logged in later while music plays: the app writes a custom-template status first
        // (not the legacy format, so the leftover-format check alone would not catch it).
        this._bio.UserId = 777;
        this._bio.OnGet = null;
        await service.ChangeUserBioAsync("🎧 X — Y", BioUpdateKind.Automatic);

        Assert.Equal(RestoreOutcome.NotDue, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Null(restore.OriginalBioForTemplate);
        Assert.Equal(["🎧 X — Y"], this._bio.Writes); // nothing "restored"
    }

    [Fact]
    public async Task Restore_CaptureReadFailures_AreRetriedBeforeGivingUp()
    {
        var service = this.Service();
        var restore = this.Restore(service);
        this._bio.OnGet = () => throw new InvalidOperationException("network");

        for (var i = 1; i < RestoreBioService.MaxCaptureReadFailures; i++)
            Assert.Equal(RestoreOutcome.Unavailable, await restore.TryRestoreAsync());

        this._bio.OnGet = null;
        this._bio.Live = "orig";
        await restore.TryRestoreAsync();
        Assert.Equal("orig", restore.OriginalBioForTemplate);
    }

    [Fact]
    public async Task Restore_GenerationOfTheTickDecision_IsHonoured()
    {
        var service = this.Service();
        var restore = new RestoreBioService(service, new Config<MainConfig>(TestConfig.Basic("""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": 60 }
            """)), this._state, Path.Combine(this._directory, "bio-state.json"));
        this._bio.Live = "original";
        await restore.CaptureFromAsync("original");
        await service.ChangeUserBioAsync("Now Playing: A - B", BioUpdateKind.Automatic);

        var tickGeneration = this._state.Generation;
        this._state.BumpGeneration(); // a /pause landed after the tick decided

        Assert.Equal(RestoreOutcome.NotDue,
            await restore.TryRestoreAsync(ignoreIdleWindow: true, expectedGeneration: tickGeneration));
        Assert.Equal("Now Playing: A - B", this._bio.Live);
    }

    [Fact]
    public async Task Restore_StateFileUnwritable_DoesNotThrow()
    {
        // The state path is a directory: every save fails — startup must still succeed.
        var statePath = Path.Combine(this._directory, "state-as-dir");
        Directory.CreateDirectory(statePath);
        var restore = new RestoreBioService(this.Service(), new Config<MainConfig>(TestConfig.Basic("""
            "RestoreBio": { "Enabled": true }
            """)), this._state, statePath);
        this._bio.Live = "original";

        await restore.InitializeAsync();

        Assert.Equal("original", restore.OriginalBioForTemplate);
    }

    // --- providers --------------------------------------------------------------------

    [Fact]
    public void Yandex_PausedPastTheEnd_IsAConfirmedPause()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var end = now.AddSeconds(-1);

        Assert.True(YandexMusicService.IsPausedPastEnd(true, "t", end, "t", now));
        Assert.False(YandexMusicService.IsPausedPastEnd(true, "t", now.AddMinutes(1), "t", now)); // before the end
        Assert.False(YandexMusicService.IsPausedPastEnd(false, "t", end, "t", now)); // playing
        Assert.False(YandexMusicService.IsPausedPastEnd(true, "other", end, "t", now)); // new track
        Assert.False(YandexMusicService.IsPausedPastEnd(true, null, null, "t", now)); // first sighting
    }

    [Fact]
    public void Spotify_IsEnabledOnlyWithACompleteConfig()
    {
        Assert.False(MainConfigValidation.IsSpotifyEnabled(TestConfig.Basic("""
            "SpotifyAccount": { "BearerToken": "x" }
            """))); // no SpotifyApp: used to crash at DI resolution with a Response
        Assert.False(MainConfigValidation.IsSpotifyEnabled(TestConfig.Basic("""
            "SpotifyApp": { "ClientId": "id", "ClientSecret": "s" }, "SpotifyAccount": { }
            """)));
        Assert.True(MainConfigValidation.IsSpotifyEnabled(TestConfig.Basic("""
            "SpotifyApp": { "ClientId": "id", "ClientSecret": "s" }, "SpotifyAccount": { "BearerToken": "x" }
            """)));
    }

    // --- formatter -----------------------------------------------------------------------

    [Fact]
    public void Template_EmptyMiddlePlaceholder_KeepsOneSeparator()
    {
        var track = new TrackInfo("Title", "Artist");

        Assert.Equal("Artist - Title",
            BioFormatter.Format("{artist} - {album} - {title}", track, new BioContext("Spotify", "🎵", null)));
    }

    [Fact]
    public void Template_BracketsInsideARealTitle_ArePreserved()
    {
        var track = new TrackInfo("Song ()", "Artist", "Album");

        Assert.Equal("Artist - Song () [Album]",
            BioFormatter.Format("{artist} - {title} [{album}]", track, new BioContext("Spotify", "🎵", null)));
        Assert.Equal("Artist - Song ()",
            BioFormatter.Format("{artist} - {title} ({duration})", track, new BioContext("Spotify", "🎵", null)));
    }

    [Fact]
    public void LengthLimit_CountsUtf16Units_LikeTheTruncationBudget()
    {
        // 66 ASCII + 2 flags = 68 graphemes but 74 UTF-16 units: it must be cut.
        var flag = "\U0001F1EA\U0001F1EA";
        var text = new string('x', 66) + flag + flag;

        var result = BioFormatter.ApplyLengthLimit(text);

        Assert.True(result.Length <= BioFormatter.MaxBioLength, $"Length is {result.Length}");
        Assert.EndsWith("...", result);
    }

    // --- bot parser ------------------------------------------------------------------------

    [Theory]
    [InlineData("/setbio\nline two", "/setbio", "line two")]
    [InlineData("/setbio\thello", "/setbio", "hello")]
    [InlineData("/current", "/current", "")]
    public void BotCommand_AnyWhitespaceSeparatesArguments(string text, string command, string args)
    {
        Assert.True(BotCommandParser.TryParse(text, "Bot", out var parsed, out var parsedArgs));
        Assert.Equal(command, parsed);
        Assert.Equal(args, parsedArgs);
    }

    // --- config store ------------------------------------------------------------------------

    [Fact]
    public async Task FailedInPlaceFallback_LeavesNoTempCopyOfTheConfig()
    {
        // Atomic rename fails (target is a directory) and so does the in-place write: the
        // temp file — a full copy of the config with its secrets — must still be removed.
        var dirTarget = Path.Combine(this._directory, "config-dir");
        Directory.CreateDirectory(dirTarget);
        var store = new ConfigStore(dirTarget) { AllowInPlaceFallback = true };

        await Assert.ThrowsAnyAsync<Exception>(() => store.PatchAsync(config => config["Secret"] = "s"));

        Assert.Empty(Directory.GetFiles(this._directory, "*.tmp"));
    }
}
