namespace TelegramMusicStatus.Services;

/// <summary>
///     Debounces track-status publications driven by the polling loop (PublishDelaySeconds):
///     a track must be observed continuously for the configured delay before it is published.
///     Time is measured with monotonic <see cref="TimeProvider" /> timestamps — no wall-clock
///     jumps, no <c>Task.Delay</c> per track and no per-track timers.
///     The pending state is cleared on a confirmed stop and on /pause.
/// </summary>
public sealed class PublishDebouncer
{
    private readonly TimeProvider _time;

    private string? _pendingKey;
    private long _firstSeen;

    public PublishDebouncer(TimeProvider time)
    {
        this._time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    ///     Decides whether the given track key may be published now. A new key (track change)
    ///     restarts the delay window and returns <c>false</c>; the same key publishes once its
    ///     continuously observed time reaches <paramref name="delay" />. With a non-positive
    ///     delay every call publishes immediately.
    /// </summary>
    public bool ShouldPublish(string key, TimeSpan delay)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        if (delay <= TimeSpan.Zero)
        {
            this._pendingKey = null;
            return true;
        }

        var now = this._time.GetTimestamp();

        if (!string.Equals(this._pendingKey, key, StringComparison.Ordinal))
        {
            // Track change (or first sighting): restart the window, publish nothing yet.
            this._pendingKey = key;
            this._firstSeen = now;
            return false;
        }

        return this._time.GetElapsedTime(this._firstSeen) >= delay;
    }

    /// <summary>Drops the pending publication (confirmed stop, /pause, manual set).</summary>
    public void Clear()
    {
        this._pendingKey = null;
    }
}
