using Hqub.Lastfm;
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
    private string? _lastBio;

    public LastFmService(IConfig<MainConfig> config)
    {
        var lastFm = config.Entries.LastFmApi
                     ?? throw new InvalidOperationException("LastFmApi is not configured.");
        this._client = new LastfmClient(lastFm.ApiKey);
        this._username = lastFm.Username;
    }

    public async Task<(bool IsPlaying, string? Bio)> GetCurrentlyPlayingStatus()
    {
        try
        {
            var currentlyPlayingPage = await this._client.User.GetRecentTracksAsync(this._username, limit: 1);
            var currentlyPlaying = currentlyPlayingPage.Items.FirstOrDefault();

            if (currentlyPlaying is not null && currentlyPlaying.NowPlaying)
            {
                this._lastBio = $"{currentlyPlaying.Name} - {currentlyPlaying.Artist?.Name ?? ""}";
                this._lastNowPlayingAt = DateTime.UtcNow;
                return (true, this._lastBio);
            }

            if (this.IsWithinTransitionGrace())
                return (true, this._lastBio);

            return (false, null);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error getting LastFM status: {ex.Message}");
            return this.IsWithinTransitionGrace() ? (true, this._lastBio) : (false, null);
        }
    }

    private bool IsWithinTransitionGrace()
    {
        return this._lastNowPlayingAt != DateTime.MinValue
               && DateTime.UtcNow - this._lastNowPlayingAt <= TransitionGrace;
    }
}
