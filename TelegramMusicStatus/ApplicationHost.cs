using Microsoft.Extensions.DependencyInjection;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus;

internal sealed class ApplicationHost
{
    private readonly CancellationTokenSource _cts = new();
    private IConfig<MainConfig>? _config;
    private ITelegramStatusService? _telegramService;
    private ISpotifyMusicService? _spotifyService;
    private ILastFmService? _lastFmService;
    private IYandexMusicService? _yandexMusicService;
    private ITasksService? _musicService;
    private int _interval;
    private int _waitInterval;
    private bool _isWaitMode;
    private bool _initialized;

    internal async Task RunAsync()
    {
        try
        {
            var configInstance = new Config<MainConfig>();
            this._config = configInstance;
            var serviceCollection = new ServiceCollection()
                .AddSingleton<IConfig<MainConfig>>(configInstance)
                .AddSingleton<ITelegramStatusService, TelegramStatusService>();
            this.AddMusicServiceRegistrations(serviceCollection, configInstance.Entries);
            var serviceProvider = serviceCollection.BuildServiceProvider(true);

            this._telegramService = serviceProvider.GetRequiredService<ITelegramStatusService>();
            await this._telegramService.InitializeAsync();
            this._initialized = true;
            this._spotifyService = serviceProvider.GetService<ISpotifyMusicService>();
            this._lastFmService = serviceProvider.GetService<ILastFmService>();
            this._yandexMusicService = serviceProvider.GetService<IYandexMusicService>();

            this._musicService = serviceProvider.GetService<ITasksService>();
            this._interval = this._config.Entries.Settings.Interval is >= 10 and <= 300
                ? this._config.Entries.Settings.Interval * 1000
                : 30000;
            this._waitInterval = this._config.Entries.Settings.WaitInterval is >= 20 and <= 600
                ? this._config.Entries.Settings.WaitInterval * 1000
                : this._interval * 2;

            while (!this._cts.IsCancellationRequested)
            {
                await this.OnTickAsync();
                if (this._cts.IsCancellationRequested) break;

                var delay = this._isWaitMode ? this._waitInterval : this._interval;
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
        try
        {
            this._cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The host already finished; nothing left to cancel.
        }
    }

    private async Task OnTickAsync()
    {
        try
        {
            if (this._spotifyService is null && this._lastFmService is null && this._yandexMusicService is null)
            {
                Utils.WriteLine(
                    "All music sources are disabled. Set SpotifyAccount, LastFmApi, and/or YandexMusicAccount in config.json.");
                this.RequestShutdown();
                return;
            }

            var isPlaying = this._musicService is not null && await this._musicService.UpdateStatusAsync();

            if (isPlaying)
            {
                if (this._isWaitMode) await this.DisableWaitMode();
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
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error in status update: {ex.Message}");
        }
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
