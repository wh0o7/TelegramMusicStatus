using System.Text.Json.Nodes;
using SharedConfig;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Net;
using TL;
using WTelegram;
using JsonArray = System.Text.Json.Nodes.JsonArray;
using Timer = System.Timers.Timer;

namespace TelegramMusicStatus.Services;

public interface ITelegramStatusService
{
    Task InitializeAsync();

    /// <summary>
    ///     Writes the bio. Returns <c>true</c> when the value is confirmed live (including
    ///     the deduplicated "already set" case), <c>false</c> on any failure. Successful
    ///     writes raise <see cref="BioChanged" />.
    /// </summary>
    Task<bool> ChangeUserBio(string? bio);

    Task SetUserDefaultBio();

    /// <summary>Reads the live bio; null means "unknown" (callers must not assume empty.</summary>
    Task<string?> GetUserBioAsync();

    /// <summary>Telegram user id of the authenticated session (0 before authentication).</summary>
    long UserId { get; }

    /// <summary>
    ///     Raised after every successfully applied bio write with the value that is now live;
    ///     awaited by the writer so persisted state always matches reality.
    /// </summary>
    event Func<string?, Task>? BioChanged;

    Task Close();
}

public class TelegramStatusService : ITelegramStatusService
{
    private readonly Client _telegramClient;
    private readonly IConfig<MainConfig> _config;
    private readonly AppState _state;
    private readonly ConfigStore _store;
    private readonly IBotNotifier? _botNotifier;
    private string? _currentBio;
    private readonly Timer _reloginTimer;

    private readonly SemaphoreSlim _authSemaphore = new(1, 1);

    /// <summary>Serialises every bio write (auto, manual, default, restore).</summary>
    private readonly SemaphoreSlim _bioGate = new(1, 1);

    private readonly object _authStateLock = new();
    private DateTime _lastAuthAttempt = DateTime.MinValue;
    private DateTime _authBlockedUntil = DateTime.MinValue;
    private int _authRetryDelayMinutes = 5;

    public event Func<string?, Task>? BioChanged;

    public long UserId => this._telegramClient.UserId;

    /// <summary>
    ///     Late-bound hook (wired by the host to <see cref="RestoreBioService" />): receives
    ///     the very first bio read, before any write, so the restore original can be captured
    ///     even when SaveCurrentBio is about to set a default bio.
    /// </summary>
    internal Func<string, Task>? InitialBioCapture { get; set; }

    public TelegramStatusService(IConfig<MainConfig> config, AppState state, ConfigStore store,
        IBotNotifier? botNotifier = null)
    {
        this._config = config;
        this._state = state;
        this._store = store ?? throw new ArgumentNullException(nameof(store));
        this._botNotifier = botNotifier;
        this._telegramClient = new Client(this.TelegramConfig);
        var account = this._config.Entries.TelegramAccount;
        if (!string.IsNullOrWhiteSpace(account.MTProxyUrl))
        {
            this._telegramClient.MTProxyUrl = account.MTProxyUrl.Trim();
            Utils.WriteLine("Telegram will use MTProxy (WTelegramClient MTProxyUrl).");
        }
        else
        {
            WTelegramSocks5.ApplyIfConfigured(this._telegramClient, account.Socks5);
            if (account.Socks5 is not null)
                Utils.WriteLine($"Telegram MTProto will use SOCKS5 {account.Socks5.Host}:{account.Socks5.Port}");
        }

        this._reloginTimer = new Timer(TimeSpan.FromHours(4).TotalMilliseconds);
        this._reloginTimer.Elapsed += (_, _) => _ = this.RunReloginCheckAsync();
    }

    /// <summary>
    ///     Default bios are read from the live config on every use so that
    ///     /reload and config edits are picked up without a restart.
    /// </summary>
    private List<string> UserBioList =>
        this._config.Entries.UserBio?.Where(bio => !string.IsNullOrEmpty(bio)).OfType<string>().ToList() ?? [];

    public async Task InitializeAsync()
    {
        await this.EnsureAuthenticated();
        await this.SaveCurrentBioToConfig();
        this._reloginTimer.Start();
    }

    private async Task RunReloginCheckAsync()
    {
        try
        {
            await this.EnsureAuthenticated(reloginOnFailedResume: true);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error in relogin timer: {ex.Message}");
        }
    }

    private async Task<bool> EnsureAuthenticated(bool reloginOnFailedResume = false)
    {
        if (!await this._authSemaphore.WaitAsync(0))
        {
            Utils.WriteLine("Authentication already in progress, skipping...");
            return false;
        }

        try
        {
            lock (this._authStateLock)
            {
                if (DateTime.UtcNow < this._authBlockedUntil)
                {
                    var remaining = this._authBlockedUntil - DateTime.UtcNow;
                    this._state.AuthState = $"blocked ~{Math.Ceiling(remaining.TotalMinutes)} min";
                    Utils.WriteLine(
                        $"Auth blocked until {this._authBlockedUntil:yyyy-MM-dd HH:mm:ss} UTC (remaining: {remaining.TotalMinutes:F1} minutes)");
                    return false;
                }

                var timeSinceLastAttempt = DateTime.UtcNow - this._lastAuthAttempt;
                if (this._lastAuthAttempt != DateTime.MinValue &&
                    timeSinceLastAttempt.TotalMinutes < this._authRetryDelayMinutes)
                {
                    Utils.WriteLine(
                        $"Too soon to retry auth. Next attempt in {this._authRetryDelayMinutes - timeSinceLastAttempt.TotalMinutes:F1} minutes");
                    return true;
                }
            }

            var useRelogin = reloginOnFailedResume;
            while (true)
            {
                try
                {
                    await this._telegramClient.LoginUserIfNeeded(null, useRelogin);
                    lock (this._authStateLock)
                    {
                        this._authRetryDelayMinutes = 5;
                        this._lastAuthAttempt = DateTime.UtcNow;
                    }

                    this._state.AuthState = "ok";
                    Utils.WriteLine("Successfully authenticated with Telegram");
                    return true;
                }
                catch (RpcException ex) when (ex.Code == 420)
                {
                    var waitSeconds = this.ExtractWaitTime(ex);
                    lock (this._authStateLock)
                    {
                        this._authBlockedUntil = DateTime.UtcNow.AddSeconds(waitSeconds);
                        this._lastAuthAttempt = DateTime.UtcNow;
                    }

                    this._state.AuthState = $"FLOOD_WAIT {waitSeconds}s";
                    Utils.WriteLine(
                        $"FLOOD_WAIT: Blocked for {waitSeconds} seconds ({waitSeconds / 60.0:F1} minutes). Will retry after {this._authBlockedUntil:yyyy-MM-dd HH:mm:ss} UTC");
                    await this.NotifyBotAsync(
                        $"🚫 Telegram FLOOD_WAIT: blocked for {waitSeconds}s, will retry automatically.");
                    return false;
                }
                catch (RpcException ex) when (ex.Code == 401 && !useRelogin && this.IsSessionError(ex))
                {
                    // Retry inline with a full re-login instead of recursing:
                    // a recursive call used to be rejected by the in-progress guard.
                    Utils.WriteLine($"Session expired ({ex.Message}). Attempting full re-login...");
                    useRelogin = true;
                }
                catch (RpcException ex)
                {
                    this._state.AuthState = $"error (code {ex.Code})";
                    lock (this._authStateLock)
                    {
                        this._authRetryDelayMinutes = Math.Min(this._authRetryDelayMinutes * 2, 60);
                        this._lastAuthAttempt = DateTime.UtcNow;
                    }

                    Utils.WriteLine($"Auth RPC error (code {ex.Code}): {ex.Message}. Next retry in {this._authRetryDelayMinutes} minutes");
                    return false;
                }
                catch (Exception ex)
                {
                    this._state.AuthState = "error";
                    lock (this._authStateLock)
                    {
                        this._authRetryDelayMinutes = Math.Min(this._authRetryDelayMinutes * 2, 60);
                        this._lastAuthAttempt = DateTime.UtcNow;
                    }

                    Utils.WriteLine($"Auth error: {ex.Message}. Next retry in {this._authRetryDelayMinutes} minutes");
                    return false;
                }
            }
        }
        finally
        {
            this._authSemaphore.Release();
        }
    }

    private bool IsSessionError(RpcException ex)
    {
        return ex.Message.Contains("AUTH_KEY_UNREGISTERED") ||
               ex.Message.Contains("SESSION_EXPIRED") ||
               ex.Message.Contains("AUTH_KEY_INVALID");
    }

    private async Task NotifyBotAsync(string message)
    {
        if (this._botNotifier is null) return;
        try
        {
            await this._botNotifier.NotifyAsync(message);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Bot notification failed: {ex.Message}");
        }
    }

    private int ExtractWaitTime(RpcException ex)
    {
        var message = ex.Message ?? string.Empty;
        if (int.TryParse(message.Replace("FLOOD_WAIT_", "").Split(' ').FirstOrDefault(), out var seconds))
            return seconds;
        return 60;
    }

    public async Task<bool> ChangeUserBio(string? bio)
    {
        // One write at a time: manual /setbio, auto-updates, default bios and restores
        // take turns instead of interleaving Telegram profile updates.
        await this._bioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await this.ChangeUserBioCoreAsync(bio).ConfigureAwait(false);
        }
        finally
        {
            this._bioGate.Release();
        }
    }

    private async Task<bool> ChangeUserBioCoreAsync(string? bio)
    {
        if (bio == this._currentBio) return true; // already live — treat as success

        try
        {
            await this._telegramClient.Account_UpdateProfile(about: bio);
            this._currentBio = bio;
            Utils.WriteLine("Bio changed to " + bio);
            await this.RaiseBioChangedAsync(bio).ConfigureAwait(false);
            return true;
        }
        catch (RpcException ex) when (ex.Code == 420)
        {
            var waitSeconds = this.ExtractWaitTime(ex);
            lock (this._authStateLock)
            {
                this._authBlockedUntil = DateTime.UtcNow.AddSeconds(waitSeconds);
            }

            Utils.WriteLine($"FLOOD_WAIT when updating bio: Blocked for {waitSeconds} seconds. Bio update skipped.");
            await this.NotifyBotAsync(
                $"🚫 Telegram FLOOD_WAIT: bio update skipped, blocked for {waitSeconds}s.");
            return false;
        }
        catch (RpcException ex) when (ex.Code == 401 || ex.Code == 403)
        {
            Utils.WriteLine($"Session error when updating bio (code {ex.Code}): {ex.Message}. Attempting to re-authenticate...");
            var authenticated = await this.EnsureAuthenticated(reloginOnFailedResume: true);
            if (authenticated)
            {
                try
                {
                    await this._telegramClient.Account_UpdateProfile(about: bio);
                    this._currentBio = bio;
                    Utils.WriteLine("Bio changed to " + bio + " (after re-authentication)");
                    await this.RaiseBioChangedAsync(bio).ConfigureAwait(false);
                    return true;
                }
                catch (Exception retryEx)
                {
                    Utils.WriteLine($"Failed to update bio after re-authentication: {retryEx.Message}");
                    return false;
                }
            }

            Utils.WriteLine("Could not re-authenticate. Bio update skipped.");
            return false;
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error updating bio: {ex.Message}. Bio update skipped.");
            return false;
        }
    }

    private async Task RaiseBioChangedAsync(string? bio)
    {
        var handlers = this.BioChanged;
        if (handlers is null) return;
        try
        {
            await handlers(bio).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"BioChanged handler failed: {ex.Message}");
        }
    }

    public Task<string?> GetUserBioAsync() => this.GetCurrentBio();

    public async Task SetUserDefaultBio()
    {
        var defaultBios = this.UserBioList;
        switch (defaultBios.Count)
        {
            case 0:
                Utils.WriteLine("Bio didn't change to default. No default bio.");
                return;
            case 1:
                await this.ChangeUserBio(defaultBios[0]);
                break;
            default:
                await this.ChangeUserBio(this.GetRandomBio(defaultBios) ?? string.Empty);
                break;
        }
    }

    private async Task SaveCurrentBioToConfig()
    {
        try
        {
            var status = await this.GetCurrentBio();
            if (status is null) return;

            // Give the restore feature the pre-write bio before anything else touches it.
            if (this.InitialBioCapture is not null)
            {
                try
                {
                    await this.InitialBioCapture(status);
                }
                catch (Exception captureEx)
                {
                    Utils.WriteLine($"Initial bio capture failed: {captureEx.Message}");
                }
            }

            if (this.UserBioList.Any(s => s == status)) return;
            this._currentBio = status;
            if (string.IsNullOrEmpty(status.Trim()) ||
                Utils.IsValidTrackInfoFormat(status, this._config.Entries.PlayingIndicator))
            {
                await this.SetUserDefaultBio();
                return;
            }

            var updatedBios = this.UserBioList.Append(status).ToArray();
            await this._store.PatchAsync(config =>
                config["UserBio"] = new JsonArray(updatedBios.Select(b => (JsonNode?)b).ToArray()));
            Utils.WriteLine($"Current bio saved to config.json UserBio ({updatedBios.Length} entries).");
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error saving current bio to config: {ex.Message}");
        }
    }

    private async Task<string?> GetCurrentBio()
    {
        try
        {
            if (this._telegramClient.UserId == 0 || this._telegramClient.User?.access_hash == null)
            {
                Utils.WriteLine("Cannot get current bio: User not authenticated");
                return null;
            }

            var result = await this._telegramClient.Users_GetFullUser(new InputUser(this._telegramClient.UserId, this._telegramClient.User.access_hash));
            return result.full_user.about;
        }
        catch (RpcException ex) when (ex.Code == 401 || ex.Code == 403)
        {
            Utils.WriteLine($"Session error when getting bio (code {ex.Code}): {ex.Message}");
            await this.EnsureAuthenticated(reloginOnFailedResume: true);
            return null;
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error getting current bio: {ex.Message}");
            return null;
        }
    }

    public Task Close()
    {
        this._reloginTimer.Stop();
        this._reloginTimer.Dispose();
        this._telegramClient.Dispose();
        return Task.CompletedTask;
    }

    private string? TelegramConfig(string what)
    {
        switch (what)
        {
            case "api_id": return this._config.Entries.TelegramAccount.ApiId;
            case "api_hash": return this._config.Entries.TelegramAccount.ApiHash;
            case "phone_number": return this._config.Entries.TelegramAccount.PhoneNumber;
            case "verification_code":
                Console.Write("Code: ");
                return Console.ReadLine();
            case "password":
                if (this._config.Entries.TelegramAccount.MfaPassword is not null)
                    return this._config.Entries.TelegramAccount.MfaPassword;
                Console.Write("Cloud password(2FA): ");
                return Console.ReadLine();

            default: return null;
        }
    }

    private string? GetRandomBio(IReadOnlyList<string> candidates)
    {
        var filteredList = candidates.Where(bio => bio != this._currentBio).ToArray();
        switch (filteredList.Length)
        {
            case 0:
                return null;
            case 1:
                return filteredList.First();
            default:
            {
                var index = Random.Shared.Next(filteredList.Length);
                return filteredList[index];
            }
        }
    }
}
