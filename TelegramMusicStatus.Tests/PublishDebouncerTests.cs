using Microsoft.Extensions.Time.Testing;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     PublishDelaySeconds semantics: monotonic TimeProvider timing, track-change restart,
///     confirmed-stop clearing — no real delays anywhere.
/// </summary>
public class PublishDebouncerTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    [Fact]
    public void ZeroDelay_PublishesImmediately_EveryTime()
    {
        var debouncer = new PublishDebouncer(new FakeTimeProvider());

        Assert.True(debouncer.ShouldPublish("A", TimeSpan.Zero));
        Assert.True(debouncer.ShouldPublish("A", TimeSpan.Zero));
        Assert.True(debouncer.ShouldPublish("B", TimeSpan.Zero));
    }

    [Fact]
    public void FirstSighting_StartsWindow_AndDoesNotPublish()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay));
        Assert.False(debouncer.ShouldPublish("A", Delay)); // still within the window
    }

    [Fact]
    public void SameTrack_PublishesOnceDelayElapsed()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(debouncer.ShouldPublish("A", Delay));
        Assert.True(debouncer.ShouldPublish("A", Delay)); // stays publishable afterwards
    }

    [Fact]
    public void TrackChange_RestartsWindow()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(9)); // A almost ready...
        Assert.False(debouncer.ShouldPublish("B", Delay)); // ...but B starts fresh
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(debouncer.ShouldPublish("B", Delay));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(debouncer.ShouldPublish("B", Delay));
    }

    [Fact]
    public void A_to_B_to_C_Sequence_PublishesEachTrackAfterItsOwnWindow()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay)); // t0: A detected
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(debouncer.ShouldPublish("B", Delay)); // t5: B detected, window restarts
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(debouncer.ShouldPublish("C", Delay)); // t10: C detected, restarts again
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(debouncer.ShouldPublish("C", Delay)); // t20: C's window elapsed
    }

    [Fact]
    public void Clear_ForgetsPendingPublication()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(10));
        debouncer.Clear(); // confirmed stop or /pause

        // The same key must start a new window after Clear (stale pending is gone).
        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(debouncer.ShouldPublish("A", Delay));
    }

    [Fact]
    public void EmptyKey_NeverPublishes()
    {
        var debouncer = new PublishDebouncer(new FakeTimeProvider());
        Assert.False(debouncer.ShouldPublish("", Delay));
        Assert.False(debouncer.ShouldPublish(null!, Delay));
    }

    [Fact]
    public void MarkInterrupted_RestartsWindowForSameKey()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        Assert.False(debouncer.ShouldPublish("A", Delay)); // t0: window starts
        time.Advance(TimeSpan.FromSeconds(10));
        debouncer.MarkInterrupted(); // provider outage during the window

        // The next sighting must re-confirm from scratch, not resume on elapsed time.
        Assert.False(debouncer.ShouldPublish("A", Delay)); // t10: window restarted
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(debouncer.ShouldPublish("A", Delay));  // t20: re-confirmed
    }

    [Fact]
    public void MarkInterrupted_WithoutPending_IsHarmless()
    {
        var time = new FakeTimeProvider();
        var debouncer = new PublishDebouncer(time);

        debouncer.MarkInterrupted(); // nothing pending — no state to corrupt

        Assert.False(debouncer.ShouldPublish("A", Delay));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(debouncer.ShouldPublish("A", Delay));
    }

    [Fact]
    public void MarkInterrupted_ZeroDelay_StillPublishesImmediately()
    {
        var debouncer = new PublishDebouncer(new FakeTimeProvider());
        _ = debouncer.ShouldPublish("A", TimeSpan.Zero);
        debouncer.MarkInterrupted();

        Assert.True(debouncer.ShouldPublish("A", TimeSpan.Zero));
    }
}
