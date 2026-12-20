using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus;

/// <summary>
///     Shared mutable application state. Also carries the publish generation counter used to
///     discard stale asynchronous work: every configuration-affecting transition (/pause,
///     /resume, /setbio, /reload, shutdown) bumps <see cref="Generation" />, and every
///     automatic bio publication checks that its captured generation is still current right
///     before writing to Telegram.
/// </summary>
public sealed class AppState
{
    private int _generation;
    private volatile bool _shuttingDown;
    private PlayedTrack? _lastPlayed;
    private int _languageOverride = -1;

    public AppState(TimeProvider timeProvider)
    {
        this.Time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.Debouncer = new PublishDebouncer(timeProvider);
        this.LastPlayingTimestamp = timeProvider.GetTimestamp();
    }

    // --- playback -----------------------------------------------------------
    public string? CurrentTrack { get; set; }
    public string? CurrentSource { get; set; }
    public bool IsPlaying { get; set; }

    /// <summary>
    ///     Last track a provider reported as playing, with its source — one immutable
    ///     reference so readers on the bot thread never see a torn track/source pair.
    /// </summary>
    public PlayedTrack? LastPlayed
    {
        get => Volatile.Read(ref this._lastPlayed);
        set => Volatile.Write(ref this._lastPlayed, value);
    }

    /// <summary>Track reported by a provider as paused (with track data), if any.</summary>
    public TrackInfo? PausedTrack { get; set; }

    /// <summary>Source label of <see cref="PausedTrack" />.</summary>
    public string? PausedSource { get; set; }

    /// <summary>
    ///     Bot language chosen with /lang that could not be saved to config.json (it then
    ///     lasts until a restart or a successful /reload); null when the config value rules.
    /// </summary>
    public BotLanguage? LanguageOverride
    {
        get
        {
            var value = Volatile.Read(ref this._languageOverride);
            return value < 0 ? null : (BotLanguage)value;
        }
        set => Volatile.Write(ref this._languageOverride, value is { } language ? (int)language : -1);
    }

    // --- lifecycle ----------------------------------------------------------
    public bool ManualPause { get; set; }
    public string AuthState { get; set; } = "Initializing...";
    public DateTime NextCheckAt { get; set; } = DateTime.Now.AddMinutes(3);

    // --- publish control ----------------------------------------------------
    public int Generation => Volatile.Read(ref this._generation);

    public void BumpGeneration()
    {
        Interlocked.Increment(ref this._generation);
    }

    /// <summary>Set once at shutdown: blocks all further automatic publications.</summary>
    public bool IsShuttingDown
    {
        get => this._shuttingDown;
        set => this._shuttingDown = value;
    }

    // --- timing -------------------------------------------------------------
    public TimeProvider Time { get; }

    /// <summary>Pending publish gate for the playing path (PublishDelaySeconds).</summary>
    public PublishDebouncer Debouncer { get; }

    /// <summary>
    ///     <see cref="TimeProvider" /> timestamp of the most recent tick that saw a playing
    ///     track; the idle window is measured from this point.
    /// </summary>
    public long LastPlayingTimestamp { get; set; }
}

/// <summary>A track together with the label of the source that reported it.</summary>
public sealed record PlayedTrack(TrackInfo Track, string Source);
