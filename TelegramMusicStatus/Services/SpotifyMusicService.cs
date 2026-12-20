using SharedConfig;
using SpotifyAPI.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

public interface ISpotifyMusicService : IMusicService;

public class SpotifyMusicService : ISpotifyMusicService
{
    private readonly IConfig<MainConfig> _config;
    private readonly ConfigStore _store;
    private readonly SpotifyClient _spotifyClient;

    public SpotifyMusicService(IConfig<MainConfig> config, ConfigStore store)
    {
        this._config = config;
        this._store = store ?? throw new ArgumentNullException(nameof(store));
        var account = this._config.Entries.SpotifyAccount
                      ?? throw new InvalidOperationException("Spotify account configuration is missing");
        if (account.Response is not null)
        {
            var authenticator = new AuthorizationCodeAuthenticator(this._config.Entries.SpotifyApp.ClientId,
                this._config.Entries.SpotifyApp.ClientSecret,
                account.Response);
            // Persist refreshed tokens so a restart never needs SpotifyBearerTokenGetter again.
            authenticator.TokenRefreshed += this.OnTokenRefreshed;

            var spotifyClientConfig = SpotifyClientConfig
                .CreateDefault()
                .WithAuthenticator(authenticator);

            this._spotifyClient = new SpotifyClient(spotifyClientConfig);
        }
        else if (account.BearerToken is not null)
        {
            this._spotifyClient = new SpotifyClient(account.BearerToken);
        }
        else
        {
            throw new InvalidOperationException("Spotify account configuration is missing");
        }

        Utils.WriteLine("Spotify client started!");
    }

    private async void OnTokenRefreshed(object? sender, AuthorizationCodeTokenResponse token)
    {
        // async void: matches the library's event signature; every failure is caught so an
        // unobserved exception can never take down the process.
        try
        {
            await this._store.PatchAsync(config =>
            {
                if (config["SpotifyAccount"] is not JsonObject spotifyAccount)
                {
                    spotifyAccount = new JsonObject();
                    config["SpotifyAccount"] = spotifyAccount;
                }

                spotifyAccount["BearerToken"] = token.AccessToken;
                spotifyAccount["Response"] = JsonSerializer.SerializeToNode(token);
            }).ConfigureAwait(false);
            Utils.WriteLine("Spotify token refreshed and saved to config.json.");
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Failed to save refreshed Spotify token: {ex.Message}");
        }
    }

    public async Task<TrackStatus> GetCurrentlyPlayingStatus()
    {
        var request = new PlayerCurrentlyPlayingRequest();
        CurrentlyPlaying? currentlyPlaying;
        try
        {
            currentlyPlaying = await this._spotifyClient.Player.GetCurrentlyPlaying(request);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error getting Spotify status: {ex.Message}");
            // Outage ≠ stop: report an error so a confirmed stop is not inferred from it.
            return TrackStatus.Error;
        }

        if (currentlyPlaying is null) return TrackStatus.Nothing;

        var track = currentlyPlaying.Item switch
        {
            FullTrack fullTrack => new TrackInfo(
                fullTrack.Name,
                string.Join(", ", fullTrack.Artists.Select(a => a.Name)),
                fullTrack.Album?.Name,
                fullTrack.DurationMs > 0 ? TimeSpan.FromMilliseconds(fullTrack.DurationMs) : null,
                fullTrack.Id,
                SpotifyUrl(fullTrack.ExternalUrls)),
            FullEpisode fullEpisode => new TrackInfo(
                fullEpisode.Name,
                fullEpisode.Show.Name,
                null,
                fullEpisode.DurationMs > 0 ? TimeSpan.FromMilliseconds(fullEpisode.DurationMs) : null,
                fullEpisode.Id,
                SpotifyUrl(fullEpisode.ExternalUrls)),
            _ => null
        };

        if (track is null)
            // An ad or an unsupported item while the player runs is not a confirmed stop.
            return currentlyPlaying.IsPlaying ? TrackStatus.Error : TrackStatus.Nothing;

        return currentlyPlaying.IsPlaying ? TrackStatus.Playing(track) : TrackStatus.Paused(track);
    }

    /// <summary>Public open.spotify.com link from the item's external URLs, if present.</summary>
    internal static string? SpotifyUrl(IReadOnlyDictionary<string, string>? externalUrls)
    {
        return externalUrls is not null && externalUrls.TryGetValue("spotify", out var url) &&
               !string.IsNullOrWhiteSpace(url)
            ? url
            : null;
    }
}
