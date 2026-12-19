namespace TelegramMusicStatus.Models;

public interface IMusicService
{
    /// <summary>
    ///     Polls the provider once. Never throws: failures are reported as
    ///     <see cref="PlayState.Error" /> so callers can distinguish an outage from a
    ///     confirmed stop.
    /// </summary>
    Task<TrackStatus> GetCurrentlyPlayingStatus();
}
