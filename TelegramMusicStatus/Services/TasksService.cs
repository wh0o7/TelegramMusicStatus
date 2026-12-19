using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

public interface ITasksService
{
    /// <summary>
    ///     Checks the configured music sources in priority order and updates the
    ///     Telegram bio of the first source that is currently playing.
    /// </summary>
    /// <returns>
    ///     <c>AnyPlaying</c> — some source reported playing;
    ///     <c>AnyConfirmed</c> — the round contains a provider-confirmed answer, i.e. the
    ///     "nothing is playing" conclusion is trustworthy (an all-provider outage yields
    ///     <c>false</c> and must not be treated as a stop).
    /// </returns>
    Task<PollResult> UpdateStatusAsync();
}

public class TasksService : ITasksService
{
    private readonly IConfig<MainConfig> _config;
    private readonly AppState _state;
    private readonly BioPublisher _publisher;
    private readonly RestoreBioService? _restore;
    private readonly List<(string Label, IMusicService Service)> _sources = [];

    public TasksService(IConfig<MainConfig> config, AppState state,
        BioPublisher publisher, RestoreBioService? restore = null,
        IYandexMusicService? yandexMusicService = null, ILastFmService? lastFmService = null,
        ISpotifyMusicService? spotifyService = null)
    {
        this._config = config;
        this._state = state;
        this._publisher = publisher;
        this._restore = restore;

        // Priority order: Spotify, then Last.fm, then Yandex Music.
        if (spotifyService is not null) this._sources.Add(("Spotify", spotifyService));
        if (lastFmService is not null) this._sources.Add(("LastFm", lastFmService));
        if (yandexMusicService is not null) this._sources.Add(("YandexMusic", yandexMusicService));
    }

    public async Task<PollResult> UpdateStatusAsync()
    {
        // Capture the generation once: any /pause, /resume, /setbio, /reload or shutdown
        // during this poll invalidates the result before it reaches Telegram.
        var generation = this._state.Generation;
        var entries = this._config.Entries;
        var anyAnswered = false;
        var anyError = false;
        TrackInfo? pausedTrack = null;
        string? pausedSource = null;

        foreach (var (label, service) in this._sources)
        {
            TrackStatus status;
            try
            {
                status = await service.GetCurrentlyPlayingStatus();
            }
            catch (Exception ex)
            {
                // A failing source must not block the remaining ones (provider isolation).
                Utils.WriteLine($"({label})   Error: {ex.Message}");
                anyError = true;
                continue;
            }

            if (status.State == PlayState.Error) anyError = true;
            else anyAnswered = true;

            switch (status.State)
            {
                case PlayState.Playing when status.Track is not null:
                {
                    var track = status.Track;
                    this._state.CurrentTrack = track.FallbackTitle;
                    this._state.CurrentSource = label;
                    this._state.PausedTrack = null;
                    this._state.PausedSource = null;

                    // A provider outage during this round forces the delayed publication to
                    // re-confirm from scratch on the next sighting (see PublishDebouncer).
                    if (anyError) this._state.Debouncer.MarkInterrupted();

                    var delay = TimeSpan.FromSeconds(Math.Max(0, entries.PublishDelaySeconds));
                    if (this._state.Debouncer.ShouldPublish(track.Key, delay))
                    {
                        var indicator = entries.PlayingIndicator ?? Utils.DefaultPlayingIndicator;
                        var bio = BioFormatter.Format(entries.BioTemplates?.Playing, track,
                            new BioContext(label, indicator, this._restore?.OriginalBioForTemplate));
                        var published = await this._publisher.PublishAutoAsync(bio, generation);
                        if (published != BioPublishResult.Updated &&
                            generation == this._state.Generation && !this._state.ManualPause &&
                            !this._state.IsShuttingDown)
                            Utils.WriteLine($"({label})   Bio publish {published} — will retry next poll.");
                    }

                    // A playing source is itself a confirmed answer.
                    return new PollResult(AnyPlaying: true, AnyConfirmed: true);
                }
                case PlayState.Paused when status.Track is not null:
                    // Remember the first paused track (priority order) for the Paused template.
                    pausedTrack ??= status.Track;
                    pausedSource ??= label;
                    Utils.WriteLine($"({label})   Paused: {status.Track.FallbackTitle}");
                    break;
                case PlayState.NoTrack:
                    Utils.WriteLine($"({label})   Nothing playing.");
                    break;
                default:
                    Utils.WriteLine($"({label})   Provider error — not treated as a stop.");
                    break;
            }
        }

        // No source is playing: publish the paused snapshot for the host-side templates.
        this._state.PausedTrack = pausedTrack;
        this._state.PausedSource = pausedSource;

        var confirmed = anyAnswered && !anyError;
        if (confirmed)
        {
            // A provider-confirmed stop clears any pending delayed publication.
            this._state.Debouncer.Clear();
        }
        else if (anyError)
        {
            // Outage: keep the pending track alive but force re-confirmation, so a stale
            // publication is never resumed purely on elapsed time after long unavailability.
            this._state.Debouncer.MarkInterrupted();
        }

        return new PollResult(AnyPlaying: false, AnyConfirmed: confirmed);
    }
}
