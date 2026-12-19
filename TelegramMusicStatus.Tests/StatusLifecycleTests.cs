using Microsoft.Extensions.Time.Testing;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Race control and polling semantics: stale generations are discarded, pause/resume/
///     setbio/shutdown gates hold, provider errors are not stops, confirmed stops clear the
///     pending delayed publication, and a failing source never blocks the others.
/// </summary>
public class StatusLifecycleTests
{
    private readonly FakeTelegramStatusService _telegram = new();
    private readonly FakeTimeProvider _time = new();
    private readonly AppState _state;

    public StatusLifecycleTests()
    {
        this._state = new AppState(this._time);
    }

    private TasksService CreateTasks(MainConfig config, FakeMusicService source, bool asSpotify = true)
    {
        var publisher = new BioPublisher(this._telegram, this._state);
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

        Assert.True(await tasks.UpdateStatusAsync());

        Assert.Equal(["Now Playing: Artist - Title"], this._telegram.Writes);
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

        Assert.Empty(this._telegram.Writes); // stale poll result must not be published
    }

    [Fact]
    public async Task ManualPause_BlocksAutomaticPublish()
    {
        this._state.ManualPause = true;
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();

        Assert.Empty(this._telegram.Writes);
    }

    [Fact]
    public async Task Shutdown_BlocksAutomaticPublish()
    {
        this._state.IsShuttingDown = true;
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        await tasks.UpdateStatusAsync();

        Assert.Empty(this._telegram.Writes);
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
        Assert.Empty(this._telegram.Writes);

        // /resume: unpause + generation bump; a fresh poll publishes normally (no second loop).
        this._state.ManualPause = false;
        this._state.BumpGeneration();
        source.Enqueue(TrackStatus.Playing(Track(id: "b")));
        await tasks.UpdateStatusAsync();

        Assert.Single(this._telegram.Writes);
    }

    [Fact]
    public async Task SetBioManual_IsNotOverwrittenByNextAutoUpdate()
    {
        var publisher = new BioPublisher(this._telegram, this._state);

        // /setbio: pause + generation bump + manual write.
        this._state.ManualPause = true;
        this._state.BumpGeneration();
        this._state.Debouncer.Clear();
        Assert.True(await publisher.PublishManualAsync("my manual bio"));

        // The next poll must not touch the bio.
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Playing(Track()));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);
        await tasks.UpdateStatusAsync();

        Assert.Equal(["my manual bio"], this._telegram.Writes);
    }

    [Fact]
    public async Task ConfirmedStop_ClearsPendingDelayedPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        // Track A detected: window starts, nothing published yet.
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Empty(this._telegram.Writes);

        // Confirmed stop clears the pending A publication.
        source.Enqueue(TrackStatus.Nothing);
        Assert.False(await tasks.UpdateStatusAsync());

        // A appears again after the stop: the window starts from scratch.
        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Empty(this._telegram.Writes); // fresh window, not a stale publish

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Single(this._telegram.Writes);
    }

    [Fact]
    public async Task ProviderError_IsNotAStop_AndKeepsPendingPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());

        // The provider fails: the pending window must survive.
        source.Enqueue(TrackStatus.Error);
        Assert.False(await tasks.UpdateStatusAsync());
        Assert.Empty(this._telegram.Writes);

        // Same track continues: its original window (started at t0) is still valid.
        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Single(this._telegram.Writes);
    }

    [Fact]
    public async Task FailingSource_DoesNotBlockRemainingSources()
    {
        var failing = new FakeMusicService();
        failing.EnqueueThrow("provider exploded");
        var working = new FakeMusicService();
        working.Enqueue(TrackStatus.Playing(Track(id: "ok")));

        var publisher = new BioPublisher(this._telegram, this._state);
        var tasks = new TasksService(new Config<MainConfig>(TestConfig.Basic()), this._state, publisher,
            restore: null,
            yandexMusicService: null,
            lastFmService: (ILastFmService?)working,
            spotifyService: (ISpotifyMusicService?)failing);

        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Single(this._telegram.Writes);
    }

    [Fact]
    public async Task PausedSource_ProducesSnapshot_WithoutPublishing()
    {
        var source = new FakeMusicService();
        source.Enqueue(TrackStatus.Paused(Track(id: "p")));
        var tasks = this.CreateTasks(TestConfig.Basic(), source);

        Assert.False(await tasks.UpdateStatusAsync());
        Assert.Empty(this._telegram.Writes);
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

        Assert.Equal(2, this._telegram.Writes.Count);
        Assert.Contains(this._telegram.Writes, w => w!.Contains("First"));
        Assert.Contains(this._telegram.Writes, w => w!.Contains("Second"));
    }

    [Fact]
    public async Task PublishDelay_DelaysFirstPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Empty(this._telegram.Writes); // first sighting starts the window

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(await tasks.UpdateStatusAsync());
        Assert.Single(this._telegram.Writes);
    }

    [Fact]
    public void BioPublisher_ChecksGenerationRightBeforeWrite()
    {
        var publisher = new BioPublisher(this._telegram, this._state);
        var captured = this._state.Generation;

        this._state.BumpGeneration(); // /pause, /reload, /setbio...

        Assert.False(publisher.PublishAutoAsync("bio", captured).GetAwaiter().GetResult());
        Assert.Empty(this._telegram.Writes);
    }

    [Fact]
    public void BioPublisher_ManualWriteBypassesPauseGate()
    {
        this._state.ManualPause = true;
        var publisher = new BioPublisher(this._telegram, this._state);

        Assert.True(publisher.PublishManualAsync("manual").GetAwaiter().GetResult());
        Assert.Equal(["manual"], this._telegram.Writes);
    }

    [Fact]
    public void DebouncerClear_OnPause_DropsPendingPublication()
    {
        var config = TestConfig.Basic(""" "PublishDelaySeconds": 10 """);
        var source = new FakeMusicService();
        var tasks = this.CreateTasks(config, source);

        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(tasks.UpdateStatusAsync().GetAwaiter().GetResult());
        Assert.Empty(this._telegram.Writes); // pending

        // /pause semantics: pause flag + generation bump + pending cleared.
        this._state.ManualPause = true;
        this._state.BumpGeneration();
        this._state.Debouncer.Clear();

        // Resume after a while: the stale pending window is gone — a new one starts.
        this._state.ManualPause = false;
        this._state.BumpGeneration();
        this._time.Advance(TimeSpan.FromSeconds(30)); // old window would have elapsed
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(tasks.UpdateStatusAsync().GetAwaiter().GetResult());
        Assert.Empty(this._telegram.Writes); // not published: window restarted

        this._time.Advance(TimeSpan.FromSeconds(10));
        source.Enqueue(TrackStatus.Playing(Track(id: "A")));
        Assert.True(tasks.UpdateStatusAsync().GetAwaiter().GetResult());
        Assert.Single(this._telegram.Writes);
    }
}
