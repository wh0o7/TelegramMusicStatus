namespace TelegramMusicStatus.Models;

/// <summary>Provider-agnostic structured track information (metadata, not a formatted bio).</summary>
public sealed record TrackInfo(
    string? Title,
    string? Artist,
    string? Album = null,
    TimeSpan? Duration = null,
    string? ProviderId = null,
    string? Url = null)
{
    /// <summary>Legacy <c>Artist - Title</c> text used for notifications and the legacy template.</summary>
    public string FallbackTitle
    {
        get
        {
            var artist = this.Artist?.Trim() ?? "";
            var title = this.Title?.Trim() ?? "";
            if (artist.Length > 0 && title.Length > 0)
                return $"{artist} - {title}";
            return title.Length > 0 ? title : artist;
        }
    }

    /// <summary>
    ///     Stable key for change detection (the public <see cref="Url" /> is deliberately not part of it): the provider id when available, otherwise a
    ///     normalised metadata combination. Never the formatted bio, so cosmetic template
    ///     changes do not count as a track change.
    /// </summary>
    public string Key =>
        !string.IsNullOrWhiteSpace(this.ProviderId)
            ? "id:" + this.ProviderId
            : "meta:" + string.Join('\n',
                (this.Artist ?? "").Trim().ToLowerInvariant(),
                (this.Title ?? "").Trim().ToLowerInvariant(),
                (this.Album ?? "").Trim().ToLowerInvariant(),
                this.Duration?.TotalMilliseconds.ToString() ?? "").ToLowerInvariant();
}

/// <summary>Playback answer from a provider — distinguishes "nothing playing" from "provider error".</summary>
public enum PlayState
{
    /// <summary>Provider explicitly reports an active track being played.</summary>
    Playing,

    /// <summary>Provider explicitly reports a paused track (track data available).</summary>
    Paused,

    /// <summary>Provider explicitly reports that nothing is playing (confirmed stop).</summary>
    NoTrack,

    /// <summary>The provider failed to answer — this must not be treated as a confirmed stop.</summary>
    Error
}

/// <summary>Result of one provider poll.</summary>
public sealed record TrackStatus(PlayState State, TrackInfo? Track)
{
    public static readonly TrackStatus Error = new(PlayState.Error, null);
    public static readonly TrackStatus Nothing = new(PlayState.NoTrack, null);

    public static TrackStatus Playing(TrackInfo? track) => new(PlayState.Playing, track);
    public static TrackStatus Paused(TrackInfo? track) => new(PlayState.Paused, track);
}

/// <summary>
///     Result of one polling round. <c>AnyConfirmed</c> distinguishes "providers agree
///     nothing is playing" from "every provider failed" — only a confirmed stop may clear
///     delayed publications or start a restore episode, never a transient outage.
/// </summary>
public sealed record PollResult(bool AnyPlaying, bool AnyConfirmed);
