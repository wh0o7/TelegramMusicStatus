namespace TelegramMusicStatus;

/// <summary>
///     Live runtime state shared between the polling loop, the Telegram status
///     service and the optional control bot.
/// </summary>
public sealed class AppState
{
    /// <summary>Track text of the last source that reported playing ("Artist - Title").</summary>
    public string? CurrentTrack { get; set; }

    /// <summary>Label of the source that reported the current track (Spotify/LastFm/YandexMusic).</summary>
    public string? CurrentSource { get; set; }

    /// <summary>Whether the last polling tick saw any source playing.</summary>
    public bool IsPlaying { get; set; }

    /// <summary>Set via bot /pause: freezes bio updates until /resume.</summary>
    public bool ManualPause { get; set; }

    /// <summary>Short human-readable Telegram auth state for /status (ok/error/FLOOD_WAIT...).</summary>
    public string AuthState { get; set; } = "unknown";

    /// <summary>Local time of the next scheduled polling tick.</summary>
    public DateTime NextCheckAt { get; set; }
}
