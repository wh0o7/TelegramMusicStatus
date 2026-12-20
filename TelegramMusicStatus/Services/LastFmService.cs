using Hqub.Lastfm;
using Hqub.Lastfm.Entities;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

public interface ILastFmService : IMusicService;

public class LastFmService : ILastFmService
{
    /// <summary>
    ///     Last.fm can briefly report no "now playing" track while switching tracks;
    ///     keep reporting "playing" for a short grace period so a track change
    ///     is not mistaken for a pause.
    /// </summary>
    private static readonly TimeSpan TransitionGrace = TimeSpan.FromSeconds(15);

    private readonly LastfmClient _client;
    private readonly string _username;
    private DateTime _lastNowPlayingAt = DateTime.MinValue;
    private TrackInfo? _lastTrack;

    public LastFmService(IConfig<MainConfig> config)
    {
        var lastFm = config.Entries.LastFmApi
                     ?? throw new InvalidOperationException("LastFmApi is not configured.");
        this._client = new LastfmClient(lastFm.ApiKey);
        this._username = lastFm.Username;
    }

    public async Task<TrackStatus> GetCurrentlyPlayingStatus()
    {
        try
        {
            var currentlyPlayingPage = await this._client.User.GetRecentTracksAsync(this._username, limit: 1);
            var currentlyPlaying = currentlyPlayingPage.Items.FirstOrDefault();

            if (currentlyPlaying is not null && currentlyPlaying.NowPlaying)
            {
                this._lastTrack = ToTrackInfo(currentlyPlaying);
                this._lastNowPlayingAt = DateTime.UtcNow;
                return TrackStatus.Playing(this._lastTrack);
            }

            if (IsWithinTransitionGrace(this._lastNowPlayingAt, DateTime.UtcNow, TransitionGrace))
                return TrackStatus.Playing(this._lastTrack);

            return TrackStatus.Nothing;
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error getting LastFM status: {ex.Message}");
            // A failed request is an outage, not a confirmed stop — but keep the grace
            // window honest so a transient error during a track change still reports playing.
            return IsWithinTransitionGrace(this._lastNowPlayingAt, DateTime.UtcNow, TransitionGrace)
                ? TrackStatus.Playing(this._lastTrack)
                : TrackStatus.Error;
        }
    }

    /// <summary>
    ///     Pure grace-window check: still "playing" if the last confirmed now-playing
    ///     observation is not older than <paramref name="grace" />.
    /// </summary>
    internal static bool IsWithinTransitionGrace(DateTime lastNowPlayingAt, DateTime now, TimeSpan grace)
    {
        return lastNowPlayingAt != DateTime.MinValue && now - lastNowPlayingAt <= grace;
    }

    internal static TrackInfo ToTrackInfo(Track track)
    {
        var durationMs = track.Duration;
        return new TrackInfo(
            track.Name,
            track.Artist?.Name,
            track.Album?.Name,
            durationMs > 0 ? TimeSpan.FromMilliseconds(durationMs) : null,
            string.IsNullOrWhiteSpace(track.MBID) ? null : track.MBID,
            string.IsNullOrWhiteSpace(track.Url) ? null : track.Url);
    }
}
