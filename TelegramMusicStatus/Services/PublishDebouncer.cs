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

    // The polling loop (ShouldPublish/MarkInterrupted) and bot commands (/pause → Clear) run
    // on different threads: every transition happens under this lock.
    private readonly object _lock = new();

    private string? _pendingKey;
    private long _firstSeen;
    private bool _interrupted;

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
        lock (this._lock)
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
                this._interrupted = false;
                return false;
            }

            if (this._interrupted)
            {
                // The previous round contained provider errors: re-confirm this track from
                // scratch instead of resuming the old window purely on elapsed time.
                this._interrupted = false;
                this._firstSeen = now;
                return false;
            }

            return this._time.GetElapsedTime(this._firstSeen) >= delay;
        }
    }

    /// <summary>
    ///     Flags the pending publication as unconfirmed: the next sighting of the same track
    ///     restarts its delay window, so a long provider outage never leads to a stale
    ///     publication being resumed on elapsed time alone.
    /// </summary>
    public void MarkInterrupted()
    {
        lock (this._lock)
        {
            if (this._pendingKey is not null) this._interrupted = true;
        }
    }

    /// <summary>Drops the pending publication (confirmed stop, /pause, manual set).</summary>
    public void Clear()
    {
        lock (this._lock)
        {
            this._pendingKey = null;
            this._interrupted = false;
        }
    }
}
