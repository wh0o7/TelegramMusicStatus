using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

public interface ITasksService
{
    /// <summary>
    ///     Checks the configured music sources in priority order and updates the
    ///     Telegram bio of the first source that is currently playing.
    /// </summary>
    /// <returns><c>true</c> if any source reported playing.</returns>
    Task<bool> UpdateStatusAsync();
}

public class TasksService : ITasksService
{
    private readonly ITelegramStatusService _telegramService;
    private readonly IConfig<MainConfig> _config;
    private readonly AppState _state;
    private readonly List<(string Label, IMusicService Service)> _sources = [];

    public TasksService(ITelegramStatusService telegramService, IConfig<MainConfig> config, AppState state,
        IYandexMusicService? yandexMusicService = null, ILastFmService? lastFmService = null,
        ISpotifyMusicService? spotifyService = null)
    {
        this._telegramService = telegramService;
        this._config = config;
        this._state = state;

        // Priority order: Spotify, then Last.fm, then Yandex Music.
        if (spotifyService is not null) this._sources.Add(("Spotify", spotifyService));
        if (lastFmService is not null) this._sources.Add(("LastFm", lastFmService));
        if (yandexMusicService is not null) this._sources.Add(("YandexMusic", yandexMusicService));
    }

    public async Task<bool> UpdateStatusAsync()
    {
        foreach (var (label, service) in this._sources)
        {
            try
            {
                var status = await service.GetCurrentlyPlayingStatus();
                if (status.Bio is null)
                {
                    Utils.WriteLine($"({label})   Player paused.");
                    continue;
                }

                Utils.WriteLine(
                    $"({label})   Current state is {(status.IsPlaying ? "playing" : "paused")}, now playing: {status.Bio}");

                if (!status.IsPlaying) continue;

                this._state.CurrentTrack = status.Bio;
                this._state.CurrentSource = label;
                await this._telegramService.ChangeUserBio(
                    Utils.FormatTrackInfo(status.Bio, this._config.Entries.PlayingIndicator));
                return true;
            }
            catch (Exception ex)
            {
                // A failing source must not block the remaining ones.
                Utils.WriteLine($"({label})   Error: {ex.Message}");
            }
        }

        return false;
    }
}
