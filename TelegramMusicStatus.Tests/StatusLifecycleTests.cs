using Microsoft.Extensions.Time.Testing;
using SharedConfig;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Race control and polling semantics against the REAL write decision point
///     (TelegramStatusService with a fake Telegram bio boundary): stale generations are
///     discarded after the write slot is acquired, pause/resume/setbio/shutdown gates hold,
///     provider errors are not confirmed stops, confirmed stops clear the pending delayed
///     publication, and a failing source never blocks the others. No network, no tokens.
/// </summary>
public class StatusLifecycleTests : IDisposable
{
    private readonly FakeBioClient _bio = new();
    private readonly TelegramStatusService _service;
    private readonly FakeTimeProvider _time = new();
    private readonly AppState _state;
    private readonly string _configPath;

    public StatusLifecycleTests()
    {
        this._state = new AppState(this._time);
        // Never written to — the store is only required by the constructor.
        this._configPath = Path.Combine(Path.GetTempPath(),
            "tms-status-tests-" + Guid.NewGuid().ToString("N") + ".json");
        this._service = new TelegramStatusService(new Config<MainConfig>(TestConfig.Basic()), this._state,
            new ConfigStore(this._configPath), botNotifier: null, bioClient: this._bio);
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(this._configPath)) File.Delete(this._configPath);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private TasksService CreateTasks(MainConfig config, FakeMusicService source, bool asSpotify = true)
    {
        var publisher = new BioPublisher(this._service);
        return new TasksService(new Config<MainConfig>(config), this._state, publisher,
            restore: null,
            yandexMusicService: asSpotify ? null : (IYandexMusicService?)source,
            lastFmService: null,
            spotifyService: asSpotify ? (ISpotifyMusicService?)source : null);
    }

    private static TrackInfo Track(string id = "id-1", string artist = "Artist", string title = "Title")
    {
        return new TrackInfo(title, artist, null, null, id);
    }

    [Fact]
    public async Task PlayingTrack_PublishesLegacyFormatOnce()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);

        Assert.Equal(["Now Playing: Artist - Title"], this._bio.Writes);
        Assert.Equal("Artist - Title", this._state.CurrentTrack);
        Assert.Equal("Spotify", this._state.CurrentSource);
    }

    [Fact]
    public async Task PauseDuringPoll_DiscardsStaleResult()
    {
        var source = new FakeMusicService();
        var state = this._state;
        source.Enqueue(async () =>
        {
            // Simulates /pause landing while the provider call is in flight.
            state.ManualPause = true;
            state.BumpGeneration();
            return TrackStatus.Playing(Track());
        });
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();

        Assert.Empty(this._bio.Writes); // stale poll result must not be published
    }

    [Fact]
    public async Task ManualPause_BlocksAutomaticPublish()
    {
        this._state.ManualPause = true;
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();

        Assert.Empty(this._bio.Writes);
    }

    [Fact]
    public async Task Shutdown_BlocksAutomaticPublish()
    {
        this._state.IsShuttingDown = true;
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();

        Assert.Empty(this._bio.Writes);
    }

    [Fact]
    public async Task Resume_UsesFreshGeneration_AndPublishesAgain()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track(id: "a")));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        // Pause → poll produces nothing.
        this._state.ManualPause = true;
        await tasks.UpdateStatusAsync();
        Assert.Empty(this._bio.Writes);

        // /resume: unpause + generation bump; a fresh poll publishes normally (no second loop).
        this._state.ManualPause = false;
        this._state.BumpGeneration();
        source.Enqueue(TrackStatus.Playing(Track(id: "b")));
        await tasks.UpdateStatusAsync();

        Assert.Single(this._bio.Writes);
    }

    [Fact]
    public async Task SetBioManual_IsNotOverwrittenByNextAutoUpdate()
    {
        var publisher = new BioPublisher(this._service);

        // /setbio: pause + generation bump + manual write.
        this._state.ManualPause = true;
        this._state.BumpGeneration();
        this._state.Debouncer.Clear();
        Assert.Equal(BioPublishResult.Updated, await publisher.PublishManualAsync("my manual bio"));

        // The next poll must not touch the bio.
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);
        await tasks.UpdateStatusAsync();

        Assert.Equal(["my manual bio"], this._bio.Writes);
    }

    [Fact]
    public async Task ConfirmedStop_ClearsPendingDelayedPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        // Track A detected: window starts, nothing published yet.
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes);

        // Confirmed stop clears the pending A publication.
        source.Enqueue(TrackStatus.Nothing);
        var stopped = await tasks.UpdateStatusAsync();
        Assert.False(stopped.AnyPlaying);
        Assert.True(stopped.AnyConfirmed); // clean provider answer

        // A appears again after the stop: the window starts from scratch.
        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes); // fresh window, not a stale publish

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Single(this._bio.Writes);
    }

    [Fact]
    public async Task ProviderError_IsNotAStop_AndReconfirmsPendingPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);

        // The provider fails: NOT a confirmed stop — the pending key survives.
        source.Enqueue(TrackStatus.Error);
        var failed = await tasks.UpdateStatusAsync();
        Assert.False(failed.AnyPlaying);
        Assert.False(failed.AnyConfirmed); // outage ≠ stop
        Assert.Empty(this._bio.Writes);

        // Same track continues, but the outage interrupted it: the next sighting restarts
        // the window (re-confirmation) instead of resuming the old one on elapsed time.
        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes); // re-confirming, not publishing a stale value

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Single(this._bio.Writes);
    }

    [Fact]
    public async Task AllProvidersError_IsNotConfirmedStop()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Error);
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        var result = await tasks.UpdateStatusAsync();

        Assert.False(result.AnyPlaying);
        Assert.False(result.AnyConfirmed); // nothing may be cleared or restored on outage
    }

    [Fact]
    public async Task MixedErrorAndCleanAnswer_IsNotConfirmedStop()
    {
        // Any error in the round makes the "nothing is playing" conclusion unconfirmed.
        var failing = new FakeMusicService();
        failing.Enqueue(TrackStatus.Nothing);
        var broken = new FakeMusicService();
        broken.EnqueueThrow("provider exploded");

        var publisher = new BioPublisher(this._service);
        var tasks = new TasksService(new Config<MainConfig>(TestConfig.Basic()), this._state, publisher,
            restore: null,
            yandexMusicService: (IYandexMusicService?)broken,
            lastFmService: (ILastFmService?)failing,
            spotifyService: null);

        var result = await tasks.UpdateStatusAsync();

        Assert.False(result.AnyPlaying);
        Assert.False(result.AnyConfirmed);
    }

    [Fact]
    public async Task FailingSource_DoesNotBlockRemainingSources()
    {
        var failing = new FakeMusicService();
        failing.EnqueueThrow("provider exploded");
        var working = new FakeMusicService();
        working.Enqueue(TrackStatus.Playing(Track(id: "ok")));

        var publisher = new BioPublisher(this._service);
        var tasks = new TasksService(new Config<MainConfig>(TestConfig.Basic()), this._state, publisher,
            restore: null,
            yandexMusicService: null,
            lastFmService: (ILastFmService?)working,
            spotifyService: (ISpotifyMusicService?)failing);

        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Single(this._bio.Writes);
    }

    [Fact]
    public async Task PausedSource_ProducesSnapshot_WithoutPublishing()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Paused(Track(id: "p")));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        var result = await tasks.UpdateStatusAsync();
        Assert.False(result.AnyPlaying);
        Assert.True(result.AnyConfirmed); // a paused track is a clean answer
        Assert.Empty(this._bio.Writes);
        Assert.NotNull(this._state.PausedTrack);
        Assert.Equal("Spotify", this._state.PausedSource);
    }

    [Fact]
    public async Task PlayingClearsPausedSnapshot()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Paused(Track(id: "p")));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);
        await tasks.UpdateStatusAsync();
        Assert.NotNull(this._state.PausedTrack);

        source.Enqueue(TrackStatus.Playing(Track(id: "n")));
        await tasks.UpdateStatusAsync();
        Assert.Null(this._state.PausedTrack);
    }

    [Fact]
    public async Task TrackChange_PublishesNewTrack_WhenDelayZero()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track(id: "1", title: "First")));
        source.Enqueue(TrackStatus.Playing(Track(id: "2", title: "Second")));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();
        await tasks.UpdateStatusAsync();

        Assert.Equal(2, this._bio.Writes.Count);
        Assert.Contains(this._bio.Writes, w => w!.Contains("First"));
        Assert.Contains(this._bio.Writes, w => w!.Contains("Second"));
    }

    [Fact]
    public async Task PublishDelay_DelaysFirstPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes); // first sighting starts the window

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Single(this._bio.Writes);
    }

    [Fact]
    public async Task BioPublisher_ChecksGenerationRightBeforeWrite()
    {
        var publisher = new BioPublisher(this._service);
        var captured = this._state.Generation;

        this._state.BumpGeneration(); // /pause, /reload, /setbio...

        Assert.Equal(BioPublishResult.Superseded, await publisher.PublishAutoAsync("bio", captured));
        Assert.Empty(this._bio.Writes);
    }

    [Fact]
    public async Task BioPublisher_ManualWriteBypassesPauseGate()
    {
        this._state.ManualPause = true;
        var publisher = new BioPublisher(this._service);

        Assert.Equal(BioPublishResult.Updated, await publisher.PublishManualAsync("manual"));
        Assert.Equal(["manual"], this._bio.Writes);
    }

    [Fact]
    public async Task DebouncerClear_OnPause_DropsPendingPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes); // pending

        // /pause semantics: pause flag + generation bump + pending cleared.
        this._state.ManualPause = true;
        this._state.BumpGeneration();
        this._state.Debouncer.Clear();

        // Resume after a while: the stale pending window is gone — a new one starts.
        this._state.ManualPause = false;
        this._state.BumpGeneration();
        this._time.Advance(TimeSpan.FromSeconds(30)); // old window would have elapsed
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Empty(this._bio.Writes); // not published: window restarted

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True((await tasks.UpdateStatusAsync()).AnyPlaying);
        Assert.Single(this._bio.Writes);
    }
}
