using Microsoft.Extensions.Time.Testing;
using SharedConfig;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Component tests for the single write decision point (real TelegramStatusService over
///     a fake Telegram bio boundary): post-acquisition generation checks, pause/shutdown
///     gates, typed outcomes, gate fairness on cancellation, bounded drain, and the
///     restore-vs-command races. No network, no tokens, no Thread.Sleep.
/// </summary>
public class TelegramBioServiceTests : IDisposable
{
    private readonly FakeBioClient _bio = new();
    private readonly TelegramStatusService _service;
    private readonly FakeTimeProvider _time = new();
    private readonly AppState _state;
    private readonly string _directory;

    public TelegramBioServiceTests()
    {
        this._state = new AppState(this._time);
        this._directory = Path.Combine(Path.GetTempPath(),
            "tms-bio-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
        this._service = new TelegramStatusService(
            new Config<MainConfig>(TestConfig.Basic()), this._state,
            new ConfigStore(Path.Combine(this._directory, "config.json")),
            botNotifier: null, bioClient: this._bio);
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

    private RestoreBioService CreateRestore(MainConfig? config = null)
    {
        return new RestoreBioService(this._service, new Config<MainConfig>(config ?? EnabledConfig()),
            this._state, Path.Combine(this._directory, "bio-state.json"));
    }

    private static MainConfig EnabledConfig(int idleSeconds = 60)
    {
        return TestConfig.Basic($$"""
            "RestoreBio": { "Enabled": true, "AfterIdleSeconds": {{idleSeconds}} }
            """);
    }

    [Fact]
    public async Task QueuedAutomaticWrite_AfterPause_IsSupersededWithoutWriting()
    {
        // Write #1 enters the slot and blocks inside Telegram.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._bio.OnSet = async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };

        var generation = this._state.Generation;
        var first = this._service.ChangeUserBioAsync("track bio", BioUpdateKind.Automatic, generation);
        await started.Task;

        // Write #2 is queued on the slot while #1 is in flight.
        var queued = this._service.ChangeUserBioAsync("queued bio", BioUpdateKind.Automatic, generation);

        // /pause lands while #2 waits — it must re-validate AFTER acquiring the slot.
        this._state.ManualPause = true;
        this._state.BumpGeneration();

        release.TrySetResult();
        Assert.Equal(BioPublishResult.Updated, await first);
        Assert.Equal(BioPublishResult.Superseded, await queued);
        Assert.Equal(["track bio"], this._bio.Writes); // the queued value never reached Telegram
    }

    [Fact]
    public async Task ManualWrite_IsAllowedWhilePaused_ButSupersededAtShutdown()
    {
        this._state.ManualPause = true;

        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("manual bio", BioUpdateKind.Manual));
        Assert.Equal(["manual bio"], this._bio.Writes);

        this._state.IsShuttingDown = true;
        Assert.Equal(BioPublishResult.Superseded,
            await this._service.ChangeUserBioAsync("later bio", BioUpdateKind.Manual));
        Assert.Equal(["manual bio"], this._bio.Writes);
    }

    [Fact]
    public async Task UnchangedValue_ReturnsUnchanged_WithoutSecondWriteOrEvent()
    {
        var events = new List<string?>();
        this._service.BioChanged += bio =>
        {
            events.Add(bio);
            return Task.CompletedTask;
        };

        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("same", BioUpdateKind.Automatic));
        Assert.Equal(BioPublishResult.Unchanged,
            await this._service.ChangeUserBioAsync("same", BioUpdateKind.Automatic));

        Assert.Single(this._bio.Writes);
        Assert.Single(events); // Unchanged raises no event
    }

    [Fact]
    public async Task RateLimited_PreCheck_ReturnsWithoutAnyNetworkRequest()
    {
        this._service.SuspendWritesFor(TimeSpan.FromMinutes(1));

        var result = await this._service.ChangeUserBioAsync("blocked", BioUpdateKind.Automatic);

        Assert.Equal(BioPublishResult.RateLimited, result);
        Assert.Equal(0, this._bio.SetCalls); // no request while FLOOD_WAIT is active
    }

    [Fact]
    public async Task FailedWrite_ReleasesTheSlot_NextWriteSucceeds()
    {
        this._bio.OnSet = _ => throw new InvalidOperationException("telegram down");
        Assert.Equal(BioPublishResult.Failed,
            await this._service.ChangeUserBioAsync("first", BioUpdateKind.Automatic));

        this._bio.OnSet = null;
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("second", BioUpdateKind.Automatic));
        Assert.Equal(["second"], this._bio.Writes);
    }

    [Fact]
    public async Task ConcurrentWrites_PreserveOrder_LastSubscriberSeesLastValue()
    {
        var seen = new List<string?>();
        this._service.BioChanged += bio =>
        {
            seen.Add(bio);
            return Task.CompletedTask;
        };

        await this._service.ChangeUserBioAsync("A", BioUpdateKind.Automatic);
        await this._service.ChangeUserBioAsync("B", BioUpdateKind.Automatic);

        Assert.Equal(["A", "B"], seen);
        Assert.Equal("B", this._bio.Live);
    }

    [Fact]
    public async Task CancelledWaiter_Throws_WithoutPoisoningTheSlot()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._bio.OnSet = async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };

        var holder = this._service.ChangeUserBioAsync("holder", BioUpdateKind.Automatic);
        await started.Task;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            this._service.ChangeUserBioAsync("cancelled", BioUpdateKind.Automatic, cancellationToken: cts.Token));

        release.TrySetResult();
        Assert.Equal(BioPublishResult.Updated, await holder);

        // The slot is free and usable afterwards.
        this._bio.OnSet = null;
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("after", BioUpdateKind.Automatic));
    }

    [Fact]
    public async Task Drain_ReturnsTrueAfterInFlightWriteSettles()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._bio.OnSet = async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };

        var inFlight = this._service.ChangeUserBioAsync("in flight", BioUpdateKind.Automatic);
        await started.Task;

        var drain = this._service.DrainWritesAsync(TimeSpan.FromSeconds(5));
        Assert.False(drain.IsCompleted); // waits for the in-flight write

        release.TrySetResult();
        await inFlight;
        Assert.True(await drain);
    }

    [Fact]
    public async Task Drain_ReturnsFalseOnTimeout_WithoutWaitingForever()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._bio.OnSet = async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };

        var inFlight = this._service.ChangeUserBioAsync("stuck", BioUpdateKind.Automatic);
        await started.Task;

        Assert.False(await this._service.DrainWritesAsync(TimeSpan.FromMilliseconds(50)));

        release.TrySetResult();
        await inFlight;
    }

    [Fact]
    public async Task Restore_SupersededWhenGenerationChangesDuringGuardRead()
    {
        // The restore captures its generation, then reads the live bio. A control command
        // (/setbio, /resume, /reload) bumps the generation while that read is in flight:
        // the guard still passes (the live bio is untouched), but the write re-validates
        // the captured generation inside the decision point and must lose.
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");

        // Simulate a track publication (last-set = track status).
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        this._bio.OnGet = () =>
        {
            this._state.BumpGeneration(); // a command lands during the guard read
            return Task.CompletedTask;
        };

        var outcome = await restore.TryRestoreAsync(ignoreIdleWindow: true);

        Assert.Equal(RestoreOutcome.NotDue, outcome); // superseded — not counted, not written
        Assert.Equal("Now Playing: Artist - Title", this._bio.Live); // nothing was overwritten
        Assert.Single(this._bio.Writes); // only the original track publication
    }

    [Fact]
    public async Task Restore_ManualWriteDuringGuardRead_LeavesManualBioAlone()
    {
        // A /setbio landing while the restore reads the live bio makes the guard fail
        // (live ≠ last-set) — the restore classifies it as a manual change and never writes.
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        this._bio.OnGet = async () =>
        {
            this._state.ManualPause = true;
            this._state.BumpGeneration();
            await this._service.ChangeUserBioAsync("user manual bio", BioUpdateKind.Manual);
        };

        var outcome = await restore.TryRestoreAsync(ignoreIdleWindow: true);

        // The /setbio during the read also moves last-set to the manual value, so the
        // guard would pass — but the generation captured before the read is stale, the
        // write is Superseded inside the decision point, and the episode survives
        // without consuming an attempt (NotDue), with the manual bio untouched.
        Assert.Equal(RestoreOutcome.NotDue, outcome);
        Assert.Equal("user manual bio", this._bio.Live); // the manual bio survived
        Assert.DoesNotContain("original bio", this._bio.Writes.Skip(1)); // no restore write
    }

    [Fact]
    public async Task PauseRestore_QueuedBehindWrite_IsSupersededByResume()
    {
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        // A write occupies the slot (manual — allowed while paused); the pause-restore
        // queues behind it on the gate.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this._bio.OnSet = async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };
        this._state.ManualPause = true;
        var occupying = this._service.ChangeUserBioAsync("other track", BioUpdateKind.Manual);
        await started.Task;

        var pauseRestore = restore.TryRestoreAsync(ignoreIdleWindow: true);

        // /resume lands while the restore waits for the slot: the restore must lose.
        this._state.ManualPause = false;
        this._state.BumpGeneration();

        release.TrySetResult();
        await occupying;
        Assert.Equal(RestoreOutcome.NotDue, await pauseRestore);

        // The original was never written after the resume.
        Assert.DoesNotContain("original bio", this._bio.Writes.Skip(1));
    }

    [Fact]
    public async Task Restore_IsAllowedAtShutdown_WhileAutomaticWritesAreNot()
    {
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        this._state.IsShuttingDown = true;

        // Automatic (e.g. a late template) is rejected...
        Assert.Equal(BioPublishResult.Superseded,
            await this._service.ChangeUserBioAsync("late template", BioUpdateKind.Automatic, this._state.Generation));

        // ...but the shutdown restore still runs.
        Assert.Equal(RestoreOutcome.Done, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal("original bio", this._bio.Live);
    }

    [Fact]
    public async Task FailedRestoreWrite_ConsumesAttempt_AndStopsAfterMax()
    {
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        this._bio.OnSet = _ => throw new InvalidOperationException("telegram down");
        for (var i = 1; i <= RestoreBioService.MaxRestoreAttempts; i++)
        {
            Assert.Equal(RestoreOutcome.NotDue, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        }

        // Budget exhausted: no further attempts (and the failure loop is bounded).
        var callsBefore = this._bio.SetCalls;
        Assert.Equal(RestoreOutcome.NotDue, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal(callsBefore, this._bio.SetCalls);
    }

    [Fact]
    public async Task RateLimitedRestore_DoesNotConsumeAttempts()
    {
        this._bio.Live = "original bio";
        var restore = this.CreateRestore();
        await restore.CaptureFromAsync("original bio");
        Assert.Equal(BioPublishResult.Updated,
            await this._service.ChangeUserBioAsync("Now Playing: Artist - Title", BioUpdateKind.Automatic));

        // Three rate-limited evaluations must not exhaust the budget — and no request goes
        // out at all: the guard read honours the FLOOD_WAIT block like the write does.
        var callsBefore = this._bio.GetCalls + this._bio.SetCalls;
        for (var i = 0; i < RestoreBioService.MaxRestoreAttempts; i++)
        {
            this._service.SuspendWritesFor(TimeSpan.FromMinutes(1));
            Assert.Equal(RestoreOutcome.Unavailable, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        }

        Assert.Equal(callsBefore, this._bio.GetCalls + this._bio.SetCalls);

        // The episode is still healthy: once the block lifts, the restore goes through.
        this._service.SuspendWritesFor(TimeSpan.FromMilliseconds(-1));
        Assert.Equal(RestoreOutcome.Done, await restore.TryRestoreAsync(ignoreIdleWindow: true));
        Assert.Equal("original bio", this._bio.Live);
    }
}
