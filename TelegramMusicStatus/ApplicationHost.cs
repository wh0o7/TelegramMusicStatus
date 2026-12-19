using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus;

internal sealed class ApplicationHost
{
    private readonly CancellationTokenSource _cts = new();
    private IConfig<MainConfig>? _config;
    private AppState _state = null!;
    private ITelegramStatusService? _telegramService;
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
            var configInstance = new Config<MainConfig>();
            this._config = configInstance;
            var entries = configInstance.Entries;

            if (entries.TelegramAccount is null)
                throw new InvalidOperationException(
                    "TelegramAccount section is missing in config.json (ApiId, ApiHash, PhoneNumber are required).");
            if (entries.Settings is null)
                throw new InvalidOperationException("Settings section is missing in config.json.");

            var appState = new AppState();
            this._state = appState;

            var serviceCollection = new ServiceCollection()
                .AddSingleton(appState)
                .AddSingleton<IConfig<MainConfig>>(configInstance)
                .AddSingleton<ITelegramStatusService, TelegramStatusService>();
            this.AddMusicServiceRegistrations(serviceCollection, entries);
            if (!string.IsNullOrWhiteSpace(entries.Bot?.Token))
            {
                serviceCollection.AddSingleton<TelegramBotService>();
                serviceCollection.AddSingleton<IBotNotifier>(sp => sp.GetRequiredService<TelegramBotService>());
            }

            var serviceProvider = serviceCollection.BuildServiceProvider(true);

            this._telegramService = serviceProvider.GetRequiredService<ITelegramStatusService>();
            await this._telegramService.InitializeAsync();
            this._initialized = true;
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

    internal void SetManualPause(bool paused)
    {
        this._state.ManualPause = paused;
        Utils.WriteLine(paused ? "Tracking paused (via bot)." : "Tracking resumed (via bot).");
    }

    internal async Task SetBioFromBotAsync(string bio)
    {
        // Pause first so the next tick cannot overwrite the manual bio.
        this.SetManualPause(true);
        if (this._telegramService is not null)
            await this._telegramService.ChangeUserBio(bio);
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
            if (entries.SpotifyAccount is not null) sources.Add("Spotify");
            if (entries.LastFmApi is not null) sources.Add("LastFm");
            if (entries.YandexMusicAccount is not null) sources.Add("YandexMusic");
            lines.Add(sources.Count > 0 ? $"Sources: {string.Join(", ", sources)}" : "Sources: none configured");
        }

        return string.Join(Environment.NewLine, lines);
    }

    internal string ReloadConfig()
    {
        try
        {
            this._config!.Reload();
            this.ApplyIntervalSettings();
            var entries = this._config.Entries;
            var notes = new List<string>
            {
                "Config reloaded.",
                $"Polling: {this._interval / 1000}s, wait: {this._waitInterval / 1000}s",
                $"Playing indicator: \"{entries.PlayingIndicator ?? "default"}\"",
                $"Deployed mode: {(entries.Settings!.IsDeployed ? "on (no pause prompts)" : "off")}"
            };
            notes.Add(string.IsNullOrWhiteSpace(entries.Bot?.Token)
                ? "Bot: disabled in config (restart the app to enable)."
                : "Bot: token changes require an app restart.");
            return string.Join(Environment.NewLine, notes);
        }
        catch (Exception ex)
        {
            return $"Config reload failed: {ex.Message}";
        }
    }

    internal string SetIntervalFromBot(string args)
    {
        if (!int.TryParse(args, out var seconds)) return "Usage: /interval <seconds> (10-300).";
        if (seconds is < 10 or > 300) return "Interval must be between 10 and 300 seconds.";

        try
        {
            ConfigPatcher.Patch(config =>
            {
                if (config["Settings"] is not JsonObject settings)
                {
                    settings = new JsonObject();
                    config["Settings"] = settings;
                }

                settings["Interval"] = seconds;
            });
            this._config!.Reload();
            this.ApplyIntervalSettings();
            Utils.WriteLine($"Polling interval changed to {seconds}s (via bot, saved to config.json).");
            return $"Interval set to {seconds}s and saved to config.json.";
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
            if (this._state.ManualPause) return;

            if (this._spotifyService is null && this._lastFmService is null && this._yandexMusicService is null)
            {
                Utils.WriteLine(
                    "All music sources are disabled. Set SpotifyAccount, LastFmApi, and/or YandexMusicAccount in config.json.");
                this.RequestShutdown();
                return;
            }

            var isPlaying = this._musicService is not null && await this._musicService.UpdateStatusAsync();
            this._state.IsPlaying = isPlaying;

            if (isPlaying)
            {
                if (this._isWaitMode) await this.DisableWaitMode();
                await this.NotifyStateAsync(true);
                return;
            }

            var settings = this._config?.Entries.Settings;
            if (settings is null || !settings.IsDeployed)
            {
                if (!await this.PausePrompt()) return;
            }

            if (!this._isWaitMode) await this.EnableWaitMode();
            if (this._telegramService is not null && settings is not null && settings.IsDefaultBioOnPause)
            {
                try
                {
                    await this._telegramService.SetUserDefaultBio();
                }
                catch (Exception ex)
                {
                    Utils.WriteLine($"Error setting default bio: {ex.Message}");
                }
            }

            await this.NotifyStateAsync(false);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error in status update: {ex.Message}");
        }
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
        var settings = this._config!.Entries.Settings
                       ?? throw new InvalidOperationException("Settings section is missing in config.json.");
        this._interval = settings.Interval is >= 10 and <= 300 ? settings.Interval * 1000 : 30000;
        this._waitInterval = settings.WaitInterval is >= 20 and <= 600
            ? settings.WaitInterval * 1000
            : this._interval * 2;

        if (settings.Interval is < 10 or > 300)
            Utils.WriteLine(
                $"Warning: Settings.Interval={settings.Interval} is outside the allowed 10-300 range; using {this._interval / 1000}s.");
        if (settings.WaitInterval is < 20 or > 600)
            Utils.WriteLine(
                $"Warning: Settings.WaitInterval={settings.WaitInterval} is outside the allowed 20-600 range; using {this._waitInterval / 1000}s.");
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
            this._bot?.Stop();
            if (this._telegramService is not null)
            {
                try
                {
                    await this._telegramService.SetUserDefaultBio();
                }
                catch (Exception ex)
                {
                    Utils.WriteLine($"Error setting default bio on exit: {ex.Message}");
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
        if (entries.SpotifyAccount is not null) services.AddSingleton<ISpotifyMusicService, SpotifyMusicService>();
        if (entries.LastFmApi is not null) services.AddSingleton<ILastFmService, LastFmService>();
        if (entries.YandexMusicAccount is not null) services.AddSingleton<IYandexMusicService, YandexMusicService>();
        if (entries.SpotifyAccount is not null || entries.LastFmApi is not null || entries.YandexMusicAccount is not null)
            services.AddSingleton<ITasksService, TasksService>();
    }
}
