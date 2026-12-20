using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SharedConfig;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus;

internal sealed class ApplicationHost
{
    private readonly CancellationTokenSource _cts = new();
    private IConfig<MainConfig>? _config;
    private ConfigStore? _configStore;
    private AppState _state = null!;
    private ITelegramStatusService? _telegramService;
    private RestoreBioService? _restore;
    private BioPublisher? _publisher;
    private ISpotifyMusicService? _spotifyService;
    private ILastFmService? _lastFmService;
    private IYandexMusicService? _yandexMusicService;
    private ITasksService? _musicService;
    private TelegramBotService? _bot;
    private int _interval;
    private int _waitInterval;
    private bool _isWaitMode;
    private bool _initialized;
    private bool? _lastNotifyPlaying;

    internal async Task RunAsync()
    {
        try
        {
            // Centralised config access: typed load through the same store that all
            // patches go through (atomic writes, in-process + cross-process locking).
            var configStore = new ConfigStore("./config.json");
            this._configStore = configStore;
            if (!File.Exists(configStore.FilePath))
                throw new FileNotFoundException(
                    "Config file 'config.json' not found. Copy config.example.json to config.json and fill in your credentials.",
                    configStore.FilePath);

            var configDoc = await configStore.ReadAsync();
            var entries = configDoc.Deserialize<MainConfig>()
                          ?? throw new InvalidOperationException("config.json is empty or is not a JSON object.");

            var validation = MainConfigValidation.Validate(entries);
            if (validation.Errors.Count > 0)
                throw new InvalidOperationException(
                    "Invalid config.json:\n- " + string.Join("\n- ", validation.Errors));
            foreach (var warning in validation.Warnings)
                Utils.WriteLine($"Config warning: {warning}");

            // Explicit opt-in for the legacy in-place write path (see ConfigStore docs).
            configStore.AllowInPlaceFallback = entries.AllowNonAtomicConfigWrites;

            var configInstance = new Config<MainConfig>(entries);
            this._config = configInstance;

            var appState = new AppState(TimeProvider.System);
            this._state = appState;

            var serviceCollection = new ServiceCollection()
                .AddSingleton(appState)
                .AddSingleton(configStore)
                .AddSingleton<IConfig<MainConfig>>(configInstance)
                .AddSingleton<TelegramStatusService>()
                .AddSingleton<ITelegramStatusService>(sp => sp.GetRequiredService<TelegramStatusService>())
                .AddSingleton<RestoreBioService>()
                .AddSingleton<BioPublisher>();
            this.AddMusicServiceRegistrations(serviceCollection, entries);
            if (!string.IsNullOrWhiteSpace(entries.Bot?.Token))
            {
                serviceCollection.AddSingleton<ILyricsClient, LrcLibLyricsClient>();
                serviceCollection.AddSingleton<TelegramBotService>();
                serviceCollection.AddSingleton<IBotNotifier>(sp => sp.GetRequiredService<TelegramBotService>());
            }

            var serviceProvider = serviceCollection.BuildServiceProvider(true);

            this._telegramService = serviceProvider.GetRequiredService<ITelegramStatusService>();
            this._restore = serviceProvider.GetRequiredService<RestoreBioService>();
            this._publisher = serviceProvider.GetRequiredService<BioPublisher>();

            // Capture the original bio before the first write (SaveCurrentBio may set a
            // default bio during InitializeAsync).
            if (this._telegramService is TelegramStatusService concreteTelegram)
                concreteTelegram.InitialBioCapture = this._restore.CaptureFromAsync;

            await this._telegramService.InitializeAsync();
            this._initialized = true;
            await this._restore.InitializeAsync();

            this._spotifyService = serviceProvider.GetService<ISpotifyMusicService>();
            this._lastFmService = serviceProvider.GetService<ILastFmService>();
            this._yandexMusicService = serviceProvider.GetService<IYandexMusicService>();
            this._musicService = serviceProvider.GetService<ITasksService>();

            this.ApplyIntervalSettings();

            this._bot = serviceProvider.GetService<TelegramBotService>();
            if (this._bot is not null)
            {
                this._bot.Bind(this);
                await this._bot.StartAsync();
            }

            while (!this._cts.IsCancellationRequested)
            {
                await this.OnTickAsync();
                if (this._cts.IsCancellationRequested) break;

                var delay = this._state.ManualPause
                    ? this._interval
                    : this._isWaitMode ? this._waitInterval : this._interval;
                this._state.NextCheckAt = DateTime.Now.AddMilliseconds(delay);
                try
                {
                    await Task.Delay(delay, this._cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error during initialization: {ex.Message}");
            throw;
        }
        finally
        {
            if (this._initialized) await this.ShutdownAsync();
            this._cts.Dispose();
        }
    }

    /// <summary>
    ///     First Ctrl+C requests a graceful shutdown; a second one force-quits.
    /// </summary>
    internal void OnConsoleCancelKeyPress(object? sender, ConsoleCancelEventArgs? e)
    {
        if (this._cts.IsCancellationRequested)
        {
            if (e is not null) e.Cancel = false;
            return;
        }

        if (e is not null) e.Cancel = true;
        Utils.WriteLine("Shutdown requested. Press Ctrl+C again to force quit.");
        this.RequestShutdown();
    }

    // — Control surface used by the bot —

    /// <summary>
    ///     Toggles the manual pause. Every transition bumps the publish generation and
    ///     clears pending delayed publications, so in-flight automatic work is discarded.
    ///     With RestoreBio.OnPause the original bio is restored right away.
    /// </summary>
    internal async Task SetManualPauseAsync(bool paused)
    {
        // Block new automatic writes first, then invalidate anything already queued.
        this._state.ManualPause = paused;
        this._state.BumpGeneration();
        if (paused) this._state.Debouncer.Clear();
        Utils.WriteLine(paused ? "Tracking paused (via bot)." : "Tracking resumed (via bot).");

        if (paused && this._telegramService is not null)
        {
            // Settle an already-started write before the pause-restore is confirmed —
            // bounded, so a hung Telegram call never blocks the command (we then proceed
            // without the ordering guarantee rather than waiting on a FLOOD_WAIT).
            var settled = await this._telegramService.DrainWritesAsync(TimeSpan.FromSeconds(3));
            if (!settled)
                Utils.WriteLine("Pause: an in-flight bio write did not settle within 3s — proceeding.");

            if (this._restore is not null && (this._config?.Entries.RestoreBio?.OnPause ?? false))
                await this._restore.TryRestoreAsync(ignoreIdleWindow: true);
        }
    }

    internal async Task<BioPublishResult> SetBioFromBotAsync(string bio)
    {
        // Pause first (generation bump included) so no automatic update can overwrite
        // the manual bio; the write itself is manual and bypasses the pause gate.
        this._state.ManualPause = true;
        this._state.BumpGeneration();
        this._state.Debouncer.Clear();
        Utils.WriteLine("Tracking paused (via bot, after /setbio).");
        if (this._publisher is null) return BioPublishResult.Failed;
        return await this._publisher.PublishManualAsync(bio);
    }

    /// <summary>Snapshot for the bot's <c>/current</c> card (playing → paused → last played).</summary>
    internal TrackCardSnapshot? GetCurrentTrackSnapshot()
    {
        // While paused the poll loop is idle, so IsPlaying is frozen: never claim "now playing".
        return CurrentTrackCard.SelectSnapshot(this._state.IsPlaying && !this._state.ManualPause,
            this._state.LastPlayed,
            this._state.PausedTrack, this._state.PausedSource);
    }

    internal string GetStatusText()
    {
        var entries = this._config?.Entries;
        var lines = new List<string>
        {
            this._state.ManualPause
                ? "State: ⏸ manual pause (auto-updates off)"
                : this._state.IsPlaying ? "State: ▶ playing" : "State: ⏸ not playing"
        };

        if (this._state.IsPlaying)
            lines.Add($"Track: {this._state.CurrentTrack ?? "unknown"} ({this._state.CurrentSource ?? "?"})");
        else if (this._state.CurrentTrack is not null)
            lines.Add($"Last track: {this._state.CurrentTrack} ({this._state.CurrentSource ?? "?"})");

        lines.Add(
            $"Polling: every {this._interval / 1000}s (wait mode: {this._waitInterval / 1000}s{(this._isWaitMode ? ", active" : "")})");
        if (!this._state.ManualPause)
            lines.Add($"Next check: {this._state.NextCheckAt:HH:mm:ss}");
        lines.Add($"Telegram auth: {this._state.AuthState}");

        if (entries is not null)
        {
            var sources = new List<string>();
            if (MainConfigValidation.IsSpotifyEnabled(entries)) sources.Add("Spotify");
            if (entries.LastFmApi is not null) sources.Add("LastFm");
            if (entries.YandexMusicAccount is not null) sources.Add("YandexMusic");
            lines.Add(sources.Count > 0 ? $"Sources: {string.Join(", ", sources)}" : "Sources: none configured");

            if (entries.PublishDelaySeconds > 0)
                lines.Add($"Publish delay: {entries.PublishDelaySeconds}s");
            lines.Add(entries.RestoreBio?.Enabled == true
                ? $"RestoreBio: on (idle window {MainConfigValidation.IdleThresholdSeconds(entries)}s)"
                : "RestoreBio: off");
            var templates = entries.BioTemplates;
            if (templates is not null)
                lines.Add(
                    $"Templates: playing={(string.IsNullOrWhiteSpace(templates.Playing) ? "legacy" : "set")}, " +
                    $"paused={(string.IsNullOrWhiteSpace(templates.Paused) ? "legacy" : "set")}, " +
                    $"idle={(string.IsNullOrWhiteSpace(templates.Idle) ? "legacy" : "set")}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    ///     Safe /reload: read → deserialize → validate → publish an immutable snapshot.
    ///     On any error the previous settings stay active. Live-applied values (intervals,
    ///     indicator, templates, owner, restore/delay options) take effect immediately;
    ///     token/credential changes require a restart (noted in the reply).
    /// </summary>
    internal async Task<string> ReloadConfigAsync()
    {
        var outcome = await ConfigReloadPipeline.ApplyAsync(this._configStore!, this._config!);
        if (!outcome.Applied)
            return "Config reload failed (old settings kept):\n- " + string.Join("\n- ", outcome.Errors);

        // One immutable snapshot is now live: bump the generation so every decision made
        // under the previous config (an in-flight poll or publication) is discarded, and
        // refresh the write-mode flag from the fresh entries.
        this.OnConfigApplied(outcome.Entries!);

        try
        {
            var entries = this._config!.Entries;
            var notes = new List<string> { "Config reloaded." };
            notes.Add("Generation bumped — publications from the previous config are discarded.");
            notes.AddRange(outcome.Warnings.Select(w => $"Warning: {w}"));
            notes.Add($"Polling: {this._interval / 1000}s, wait: {this._waitInterval / 1000}s");
            notes.Add($"Playing indicator: \"{entries.PlayingIndicator ?? "default"}\"");
            notes.Add($"Deployed mode: {(entries.Settings!.IsDeployed ? "on (no pause prompts)" : "off")}");
            notes.Add(entries.PublishDelaySeconds > 0
                ? $"Publish delay: {entries.PublishDelaySeconds}s"
                : "Publish delay: off (immediate)");
            notes.Add(entries.RestoreBio?.Enabled == true
                ? $"RestoreBio: on (idle {MainConfigValidation.IdleThresholdSeconds(entries)}s, " +
                  $"onPause={entries.RestoreBio.OnPause}, onShutdown={entries.RestoreBio.OnShutdown})"
                : "RestoreBio: off");
            notes.Add(string.IsNullOrWhiteSpace(entries.Bot?.Token)
                ? "Bot: disabled in config (restart the app to enable)."
                : TelegramBotService.ResolveOwnerUserId(entries.Bot) is null
                    ? "Bot: running, but management commands are disabled — set Bot.OwnerUserId."
                    : "Bot: owner changes apply immediately; token changes require a restart.");
            notes.Add("Spotify/LastFm/Yandex credential changes require an app restart.");
            return string.Join(Environment.NewLine, notes);
        }
        catch (Exception ex)
        {
            return $"Config reload failed: {ex.Message}";
        }
    }

    /// <summary>
    ///     After a validated snapshot went live: discard decisions made under the previous
    ///     config, refresh the write mode and the polling intervals.
    /// </summary>
    private void OnConfigApplied(MainConfig entries)
    {
        this._state.BumpGeneration();
        this._configStore!.AllowInPlaceFallback = entries.AllowNonAtomicConfigWrites;
        this.ApplyIntervalSettings();
    }

    internal async Task<string> SetIntervalFromBotAsync(string args)
    {
        if (!int.TryParse(args, out var seconds)) return "Usage: /interval <seconds> (10-300).";
        if (seconds is < 10 or > 300) return "Interval must be between 10 and 300 seconds.";

        try
        {
            await this._configStore!.PatchAsync(config =>
            {
                if (config["Settings"] is not JsonObject settings)
                {
                    settings = new JsonObject();
                    config["Settings"] = settings;
                }

                settings["Interval"] = seconds;
            });

            // Same validated pipeline as /reload: the file may contain other (hand-made)
            // edits, which must never go live unvalidated.
            var outcome = await ConfigReloadPipeline.ApplyAsync(this._configStore, this._config!);
            if (!outcome.Applied)
                return $"Interval {seconds}s saved to config.json, but the file has errors, so live " +
                       "settings were NOT reloaded (old settings kept):\n- " + string.Join("\n- ", outcome.Errors);

            this.OnConfigApplied(outcome.Entries!);
            Utils.WriteLine($"Polling interval changed to {seconds}s (via bot, saved to config.json).");
            var reply = $"Interval set to {seconds}s and saved to config.json (config re-validated and reloaded).";
            return outcome.Warnings.Count == 0
                ? reply
                : reply + "\n" + string.Join("\n", outcome.Warnings.Select(w => $"Warning: {w}"));
        }
        catch (Exception ex)
        {
            return $"Failed to set interval: {ex.Message}";
        }
    }

    // — Polling loop —

    private async Task OnTickAsync()
    {
        try
        {
            if (this._state.IsShuttingDown) return;
            if (this._state.ManualPause) return;

            if (this._spotifyService is null && this._lastFmService is null && this._yandexMusicService is null)
            {
                Utils.WriteLine(
                    "All music sources are disabled. Set SpotifyAccount, LastFmApi, and/or YandexMusicAccount in config.json.");
                this.RequestShutdown();
                return;
            }

            // Capture once: a /pause, /setbio, /reload or shutdown during this poll makes
            // every publication below stale (checked again right before each write).
            var generation = this._state.Generation;

            var poll = this._musicService is not null
                ? await this._musicService.UpdateStatusAsync()
                : new PollResult(AnyPlaying: false, AnyConfirmed: false);

            // The poll ran under the old configuration/pause state: discard it entirely —
            // the next tick re-reads everything under the fresh state.
            if (generation != this._state.Generation || this._state.IsShuttingDown)
            {
                Utils.WriteLine("Poll result discarded (pause, config or shutdown changed during the poll).");
                return;
            }

            this._state.IsPlaying = poll.AnyPlaying;

            if (poll.AnyPlaying)
            {
                this._restore?.NotePlaying();
                if (this._isWaitMode) await this.DisableWaitMode();
                await this.NotifyStateAsync(true);
                return;
            }

            // A provider-confirmed stop ends the playing episode; an all-provider outage is
            // NOT a stop (no restore start, no bio block, no "paused" notification).
            if (poll.AnyConfirmed) await this._restore.NoteStoppedSafeAsync();
            else Utils.WriteLine("Music providers did not confirm a stop (errors) — state unknown, nothing restored.");

            var entries = this._config?.Entries;
            var settings = entries?.Settings;
            // The interactive prompt follows a confirmed stop only: an outage is not a pause,
            // and any answer but Y would shut the app down.
            if (poll.AnyConfirmed && (settings is null || !settings.IsDeployed))
            {
                if (!await this.PausePrompt()) return;
            }

            if (poll.AnyConfirmed && !this._isWaitMode) await this.EnableWaitMode();

            if (poll.AnyConfirmed && entries is not null && generation == this._state.Generation &&
                !this._state.IsShuttingDown)
            {
                var handled = await this.TryIdleRestoreOrTemplateAsync(entries, generation);
                if (!handled && settings is not null && settings.IsDefaultBioOnPause &&
                    this._telegramService is not null &&
                    generation == this._state.Generation && !this._state.IsShuttingDown)
                {
                    try
                    {
                        await this._telegramService.SetUserDefaultBioAsync(BioUpdateKind.Automatic, generation);
                    }
                    catch (Exception ex)
                    {
                        Utils.WriteLine($"Error setting default bio: {ex.Message}");
                    }
                }
            }

            if (poll.AnyConfirmed) await this.NotifyStateAsync(false);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error in status update: {ex.Message}");
        }
    }

    /// <summary>
    ///     Not-playing bio priority (spec): restore after the idle window when enabled
    ///     (Done/UserModified stops here), otherwise the Paused template inside the window,
    ///     otherwise the Idle template after the window; returns whether a template handled
    ///     this tick (so the default-bio fallback must not run).
    /// </summary>
    private async Task<bool> TryIdleRestoreOrTemplateAsync(MainConfig entries, int generation)
    {
        if (this._restore is not null)
        {
            var outcome = await this._restore.TryRestoreAsync(expectedGeneration: generation);
            if (outcome is RestoreOutcome.Done or RestoreOutcome.UserModified or RestoreOutcome.AlreadyDone)
                return true;
        }

        var indicator = entries.PlayingIndicator ?? Utils.DefaultPlayingIndicator;
        var original = this._restore?.OriginalBioForTemplate;

        if (entries.BioTemplates?.Paused is { } pausedTemplate && !string.IsNullOrWhiteSpace(pausedTemplate) &&
            this._state.PausedTrack is not null)
        {
            var bio = BioFormatter.Format(pausedTemplate, this._state.PausedTrack,
                new BioContext(this._state.PausedSource, indicator, original));
            if (IsTemplateHandled(await this._publisher!.PublishAutoAsync(bio, generation)))
                return true;
        }

        var idleThreshold = TimeSpan.FromSeconds(this._restore?.IdleThresholdSeconds
                                                   ?? MainConfigValidation.DefaultIdleSeconds);
        var idle = this._state.Time.GetElapsedTime(this._state.LastPlayingTimestamp);
        if (entries.BioTemplates?.Idle is { } idleTemplate && !string.IsNullOrWhiteSpace(idleTemplate) &&
            idle >= idleThreshold)
        {
            var bio = BioFormatter.Format(idleTemplate, null, new BioContext(null, indicator, original));
            if (IsTemplateHandled(await this._publisher!.PublishAutoAsync(bio, generation)))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     A template result that must stop the default-bio fallback: written, already in place
    ///     (Unchanged — otherwise the default bio and the template would alternate every tick),
    ///     rate-limited or superseded. Only a real failure falls through to the default bio.
    /// </summary>
    internal static bool IsTemplateHandled(BioPublishResult result)
    {
        return result != BioPublishResult.Failed;
    }

    private async Task NotifyStateAsync(bool isPlaying)
    {
        if (this._lastNotifyPlaying == isPlaying) return;
        this._lastNotifyPlaying = isPlaying;

        if (this._bot is null) return;
        if (this._config?.Entries.Bot is not { NotifyOnStateChange: true }) return;

        var message = isPlaying
            ? $"🎵 Playing: {this._state.CurrentTrack ?? "unknown track"} ({this._state.CurrentSource ?? "?"})"
            : "⏸ Music paused.";
        await this._bot.NotifyAsync(message);
    }

    private void ApplyIntervalSettings()
    {
        // Validation already warned about out-of-range values; here they only fall back.
        var settings = this._config!.Entries.Settings
                       ?? throw new InvalidOperationException("Settings section is missing in config.json.");
        this._interval = settings.Interval is >= 10 and <= 300 ? settings.Interval * 1000 : 30000;
        this._waitInterval = settings.WaitInterval is >= 20 and <= 600
            ? settings.WaitInterval * 1000
            : this._interval * 2;
    }

    private Task<bool> PausePrompt()
    {
        Utils.WriteLine("Music playback has paused. Do you want to continue? Y/N");
        var answer = Console.ReadLine();
        if (answer?.ToUpperInvariant() is "Y")
        {
            Utils.WriteLine("The application continued to run.");
            return Task.FromResult(true);
        }

        this.RequestShutdown();
        return Task.FromResult(false);
    }

    private void RequestShutdown()
    {
        try
        {
            this._cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already shut down.
        }
    }

    private async Task ShutdownAsync()
    {
        try
        {
            // Block all further automatic publications and discard in-flight ones.
            this._state.IsShuttingDown = true;
            this._state.BumpGeneration();

            this._bot?.Stop();
            if (this._telegramService is not null)
            {
                // Priority: RestoreBio (enabled + OnShutdown) replaces the unconditional
                // default-bio write; Done/UserModified both mean "leave the bio alone".
                var restoreHandled = false;
                if (this._restore is not null && this._restore.Enabled &&
                    (this._config?.Entries.RestoreBio?.OnShutdown ?? false))
                {
                    var (outcome, timedOut) = await this.TryShutdownRestoreAsync();
                    // A restore still in flight may land after the budget: queuing the default
                    // bio behind it would overwrite the original it is about to restore.
                    restoreHandled = timedOut || outcome is RestoreOutcome.Done or RestoreOutcome.UserModified
                        or RestoreOutcome.AlreadyDone;
                    Utils.WriteLine(timedOut
                        ? "Shutdown bio restore did not settle within 5s — default bio skipped."
                        : $"Shutdown bio restore: {outcome}.");
                }

                if (!restoreHandled)
                {
                    // Bounded like the restore itself: the first Ctrl+C must never hang on
                    // a slow Telegram call (a second Ctrl+C still force-quits regardless).
                    try
                    {
                        var defaultBioTask = this._telegramService
                            .SetUserDefaultBioAsync(BioUpdateKind.Restore);
                        var winner = await Task.WhenAny(defaultBioTask, Task.Delay(TimeSpan.FromSeconds(5)));
                        if (winner == defaultBioTask) await defaultBioTask;
                        else Utils.WriteLine("Default bio on exit did not settle within 5s — skipping.");
                    }
                    catch (Exception ex)
                    {
                        Utils.WriteLine($"Error setting default bio on exit: {ex.Message}");
                    }
                }

                Utils.WriteLine("Closing the application gracefully...");
                try
                {
                    await this._telegramService.Close();
                }
                catch (Exception ex)
                {
                    Utils.WriteLine($"Error closing Telegram service: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error during shutdown: {ex.Message}");
        }
    }

    /// <summary>
    ///     Shutdown restore with its own limited time budget: the first Ctrl+C never hangs
    ///     on a slow Telegram call, and a second Ctrl+C still force-quits.
    /// </summary>
    private async Task<(RestoreOutcome Outcome, bool TimedOut)> TryShutdownRestoreAsync()
    {
        try
        {
            var restoreTask = this._restore!.TryRestoreAsync(ignoreIdleWindow: true);
            var winner = await Task.WhenAny(restoreTask, Task.Delay(TimeSpan.FromSeconds(5)));
            return winner == restoreTask ? (await restoreTask, false) : (RestoreOutcome.NotDue, true);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Shutdown restore failed: {ex.Message}");
            return (RestoreOutcome.Unavailable, false);
        }
    }

    private Task EnableWaitMode()
    {
        this._isWaitMode = true;
        Utils.WriteLine($"Wait mode enabled. Current interval is {this._waitInterval / 1000}s");
        return Task.CompletedTask;
    }

    private Task DisableWaitMode()
    {
        this._isWaitMode = false;
        Utils.WriteLine($"Wait mode disabled. Current interval is {this._interval / 1000}s");
        return Task.CompletedTask;
    }

    private void AddMusicServiceRegistrations(IServiceCollection services, MainConfig entries)
    {
        var spotify = MainConfigValidation.IsSpotifyEnabled(entries);
        if (spotify) services.AddSingleton<ISpotifyMusicService, SpotifyMusicService>();
        if (entries.LastFmApi is not null) services.AddSingleton<ILastFmService, LastFmService>();
        if (entries.YandexMusicAccount is not null) services.AddSingleton<IYandexMusicService, YandexMusicService>();
        if (spotify || entries.LastFmApi is not null || entries.YandexMusicAccount is not null)
            services.AddSingleton<ITasksService, TasksService>();
    }
}

internal static class RestoreHostExtensions
{
    /// <summary>Null-safe NoteStopped (host may run without the restore feature wired).</summary>
    internal static Task NoteStoppedSafeAsync(this RestoreBioService? restore)
    {
        return restore is null ? Task.CompletedTask : restore.NoteStoppedAsync();
    }
}
