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
    ///     The single decision point for every bio write. Validates the request against the
    ///     current pause/shutdown/generation state <b>after</b> acquiring the write slot, so a
    ///     queued publication started under older conditions is discarded instead of published.
    ///     Returns a typed outcome and never throws for Telegram errors.
    /// </summary>
    Task<BioPublishResult> ChangeUserBioAsync(string? bio, BioUpdateKind kind,
        int? expectedGeneration = null, CancellationToken cancellationToken = default);

    /// <summary>Picks a random bio from UserBio and writes it through the decision point.</summary>
    Task<BioPublishResult> SetUserDefaultBioAsync(BioUpdateKind kind, int? expectedGeneration = null);

    /// <summary>
    ///     Waits (bounded) until no bio write is in flight, so /pause can let an already
    ///     started write settle before the pause-restore. Returns <c>false</c> on timeout —
    ///     the caller proceeds without the guarantee instead of blocking forever.
    /// </summary>
    Task<bool> DrainWritesAsync(TimeSpan timeout);

    /// <summary>Reads the live bio; null means "unknown" (callers must not assume empty.</summary>
    Task<string?> GetUserBioAsync();

    /// <summary>Telegram user id of the authenticated session (0 before authentication).</summary>
    long UserId { get; }

    /// <summary>
    ///     Raised after every confirmed (Updated) bio write with the value that is now live;
    ///     awaited by the writer so persisted state always matches reality. Never raised for
    ///     Unchanged, Superseded, RateLimited or Failed outcomes.
    /// </summary>
    event Func<string?, Task>? BioChanged;

    Task Close();
}

public class TelegramStatusService : ITelegramStatusService
{
    private Client? _telegramClient;

    /// <summary>
    ///     The live WTelegram client. Created lazily in <see cref="InitializeAsync" /> —
    ///     constructing it eagerly would touch the on-disk session file from every
    ///     construction site (unit tests construct the service without any network).
    /// </summary>
    private Client Telegram =>
        this._telegramClient ?? throw new InvalidOperationException("Telegram client is not initialized yet.");
    private readonly IConfig<MainConfig> _config;
    private readonly AppState _state;
    private readonly ConfigStore _store;
    private readonly IBotNotifier? _botNotifier;
    private ITelegramBioClient? _bioClient;

    /// <summary>The bio boundary: the injected test fake, or the adapter over <see cref="Telegram" />.</summary>
    private ITelegramBioClient Bio => this._bioClient ??= new WTelegramBioClient(this.Telegram);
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

    /// <summary>Logged-in account id (0 while not authenticated), read through the bio boundary.</summary>
    public long UserId => this._bioClient?.UserId ?? this._telegramClient?.UserId ?? 0;

    /// <summary>
    ///     Late-bound hook (wired by the host to <see cref="RestoreBioService" />): receives
    ///     the very first bio read, before any write, so the restore original can be captured
    ///     even when SaveCurrentBio is about to set a default bio.
    /// </summary>
    internal Func<string, Task>? InitialBioCapture { get; set; }

    public TelegramStatusService(IConfig<MainConfig> config, AppState state, ConfigStore store,
        IBotNotifier? botNotifier = null)
        : this(config, state, store, botNotifier, bioClient: null)
    {
    }

    /// <summary>Internal seam for tests: substitutes the Telegram bio boundary.</summary>
    internal TelegramStatusService(IConfig<MainConfig> config, AppState state, ConfigStore store,
        IBotNotifier? botNotifier, ITelegramBioClient? bioClient)
    {
        this._config = config;
        this._state = state;
        this._store = store ?? throw new ArgumentNullException(nameof(store));
        this._botNotifier = botNotifier;
        this._bioClient = bioClient; // null → the production adapter is built with the client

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
        this.InitializeTelegramClient();
        await this.EnsureAuthenticated();
        await this.SaveCurrentBioToConfig();
        this._reloginTimer.Start();
    }

    /// <summary>
    ///     Creates the WTelegram client on first use (proxy settings included). Kept out of
    ///     the constructor so that construction alone never touches the session file or the
    ///     network — unit tests build the service and drive it through the bio boundary only.
    /// </summary>
    private void InitializeTelegramClient()
    {
        if (this._telegramClient is not null) return;

        var client = new Client(this.TelegramConfig);
        var account = this._config.Entries.TelegramAccount;
        if (!string.IsNullOrWhiteSpace(account.MTProxyUrl))
        {
            client.MTProxyUrl = account.MTProxyUrl.Trim();
            Utils.WriteLine("Telegram will use MTProxy (WTelegramClient MTProxyUrl).");
        }
        else
        {
            WTelegramSocks5.ApplyIfConfigured(client, account.Socks5);
            if (account.Socks5 is not null)
                Utils.WriteLine($"Telegram MTProto will use SOCKS5 {account.Socks5.Host}:{account.Socks5.Port}");
        }

        this._telegramClient = client;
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
                    // Not authenticated by this call: callers must not retry as if it were.
                    return false;
                }
            }

            var useRelogin = reloginOnFailedResume;
            while (true)
            {
                try
                {
                    await this.Telegram.LoginUserIfNeeded(null, useRelogin);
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
                    var waitSeconds = ExtractWaitTime(ex);
                    lock (this._authStateLock)
                    {
                        this._authBlockedUntil = DateTime.UtcNow.AddSeconds(waitSeconds);
                        this._lastAuthAttempt = DateTime.UtcNow;
                    }

                    this._state.AuthState = $"FLOOD_WAIT {waitSeconds}s";
                    Utils.WriteLine(
                        $"FLOOD_WAIT: Blocked for {waitSeconds} seconds ({waitSeconds / 60.0:F1} minutes). Will retry after {this._authBlockedUntil:yyyy-MM-dd HH:mm:ss} UTC");
                    await this.NotifyBotAsync(BotText.Pick(this.BotLang,
                        $"🚫 Telegram FLOOD_WAIT: blocked for {waitSeconds}s, will retry automatically.",
                        $"🚫 Telegram FLOOD_WAIT: блокировка на {waitSeconds} с, повтор будет автоматически."));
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

    /// <summary>Language of bot notifications (runtime /lang choice or the config default).</summary>
    private BotLanguage BotLang => BotText.Effective(this._state, this._config.Entries);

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

    /// <summary>
    ///     FLOOD_WAIT duration. WTelegramClient normalises the message to "FLOOD_WAIT_X" and
    ///     carries the number in <see cref="RpcException.X" />; the message is parsed only as
    ///     a fallback for other client versions.
    /// </summary>
    internal static int ExtractWaitTime(RpcException ex)
    {
        if (ex.X > 0) return ex.X;
        var message = ex.Message ?? string.Empty;
        if (int.TryParse(message.Replace("FLOOD_WAIT_", "").Split(' ').FirstOrDefault(), out var seconds) &&
            seconds > 0)
            return seconds;
        return 60;
    }

    /// <summary>
    ///     The single decision point for every bio write. The pause/shutdown/generation check
    ///     runs <b>after</b> the write slot is acquired: a publication queued behind another
    ///     write re-validates against the live state, so a /pause, /setbio, /reload or
    ///     shutdown that happened while it waited discards it instead of publishing stale
    ///     data. Manual and restore writes bypass the pause gate (cause-driven) but still
    ///     honour the generation check. Never throws for Telegram errors.
    /// </summary>
    public async Task<BioPublishResult> ChangeUserBioAsync(string? bio, BioUpdateKind kind,
        int? expectedGeneration = null, CancellationToken cancellationToken = default)
    {
        // One write at a time: manual /setbio, auto-updates, default bios and restores
        // take turns instead of interleaving Telegram profile updates.
        await this._bioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var invalidated = this.ValidateStillCurrent(kind, expectedGeneration);
            if (invalidated is not null) return invalidated.Value;

            // FLOOD_WAIT pre-check: while blocked, never issue a network request at all —
            // this is what keeps a per-tick publish loop from hammering Telegram.
            lock (this._authStateLock)
            {
                if (DateTime.UtcNow < this._authBlockedUntil) return BioPublishResult.RateLimited;
            }

            return await this.ChangeUserBioCoreAsync(bio, kind, expectedGeneration).ConfigureAwait(false);
        }
        finally
        {
            this._bioGate.Release();
        }
    }

    /// <summary>
    ///     Authoritative validation, run inside the write slot (and again after a re-login):
    ///     automatic writes require an unpaused, live app and a current generation; manual
    ///     writes are only rejected at shutdown; restore writes are cause-driven and judged
    ///     by the generation alone (the caller decides whether the cause is still active).
    /// </summary>
    private BioPublishResult? ValidateStillCurrent(BioUpdateKind kind, int? expectedGeneration)
    {
        switch (kind)
        {
            case BioUpdateKind.Automatic:
                if (this._state.ManualPause || this._state.IsShuttingDown)
                    return BioPublishResult.Superseded;
                break;
            case BioUpdateKind.Manual:
                if (this._state.IsShuttingDown)
                    return BioPublishResult.Superseded;
                break;
            case BioUpdateKind.Restore:
                // Pause/shutdown restores are legitimate at shutdown — only staleness matters.
                break;
        }

        if (expectedGeneration is { } expected && expected != this._state.Generation)
            return BioPublishResult.Superseded;

        return null;
    }

    private async Task<BioPublishResult> ChangeUserBioCoreAsync(string? bio, BioUpdateKind kind,
        int? expectedGeneration)
    {
        // Deduplicated "already set": no request, no event, reported truthfully as Unchanged.
        if (bio == this._currentBio) return BioPublishResult.Unchanged;

        try
        {
            await this.Bio.SetBioAsync(bio).ConfigureAwait(false);
            return await this.MarkUpdatedAsync(bio).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.Code == 420)
        {
            var waitSeconds = ExtractWaitTime(ex);
            lock (this._authStateLock)
            {
                this._authBlockedUntil = DateTime.UtcNow.AddSeconds(waitSeconds);
            }

            Utils.WriteLine($"FLOOD_WAIT when updating bio: Blocked for {waitSeconds} seconds. Bio update skipped.");
            await this.NotifyBotAsync(BotText.Pick(this.BotLang,
                $"🚫 Telegram FLOOD_WAIT: bio update skipped, blocked for {waitSeconds}s.",
                $"🚫 Telegram FLOOD_WAIT: обновление био пропущено, блокировка на {waitSeconds} с."));
            return BioPublishResult.RateLimited;
        }
        catch (RpcException ex) when (ex.Code == 401 || ex.Code == 403)
        {
            Utils.WriteLine($"Session error when updating bio (code {ex.Code}): {ex.Message}. Attempting to re-authenticate...");
            var authenticated = await this.EnsureAuthenticated(reloginOnFailedResume: true).ConfigureAwait(false);
            if (authenticated)
            {
                // The re-login can take a while: re-validate against the live state, the
                // same way we do after waiting on the write slot.
                var invalidated = this.ValidateStillCurrent(kind, expectedGeneration);
                if (invalidated is not null) return invalidated.Value;

                try
                {
                    await this.Bio.SetBioAsync(bio).ConfigureAwait(false);
                    return await this.MarkUpdatedAsync(bio, " (after re-authentication)")
                        .ConfigureAwait(false);
                }
                catch (RpcException retryEx) when (retryEx.Code == 420)
                {
                    var retryWait = ExtractWaitTime(retryEx);
                    lock (this._authStateLock)
                    {
                        this._authBlockedUntil = DateTime.UtcNow.AddSeconds(retryWait);
                    }

                    return BioPublishResult.RateLimited;
                }
                catch (Exception retryEx)
                {
                    Utils.WriteLine($"Failed to update bio after re-authentication: {retryEx.Message}");
                    return BioPublishResult.Failed;
                }
            }

            Utils.WriteLine("Could not re-authenticate. Bio update skipped.");
            return BioPublishResult.Failed;
        }
        catch (OperationCanceledException)
        {
            throw; // standard cancellation, never masked as a Telegram failure
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Error updating bio: {ex.Message}. Bio update skipped.");
            return BioPublishResult.Failed;
        }
    }

    /// <summary>Records a confirmed write and raises <see cref="BioChanged" />.</summary>
    private async Task<BioPublishResult> MarkUpdatedAsync(string? bio, string logSuffix = "")
    {
        this._currentBio = bio;
        Utils.WriteLine("Bio changed to " + bio + logSuffix);
        var handlers = this.BioChanged;
        if (handlers is not null)
        {
            try
            {
                await handlers(bio).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Utils.WriteLine($"BioChanged handler failed: {ex.Message}");
            }
        }

        return BioPublishResult.Updated;
    }

    /// <summary>
    ///     Waits (bounded) until no bio write is in flight so /pause can let an already
    ///     started write settle before confirming. Returns <c>false</c> on timeout.
    /// </summary>
    public async Task<bool> DrainWritesAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await this._bioGate.WaitAsync(cts.Token).ConfigureAwait(false);
            this._bioGate.Release();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false; // an in-flight write outlasted the budget — caller proceeds
        }
    }

    public Task<string?> GetUserBioAsync() => this.GetCurrentBio();

    public async Task<BioPublishResult> SetUserDefaultBioAsync(BioUpdateKind kind,
        int? expectedGeneration = null)
    {
        var defaultBios = this.UserBioList;
        switch (defaultBios.Count)
        {
            case 0:
                Utils.WriteLine("Bio didn't change to default. No default bio.");
                return BioPublishResult.Unchanged;
            case 1:
                return await this.ChangeUserBioAsync(defaultBios[0], kind, expectedGeneration)
                    .ConfigureAwait(false);
            default:
                // Every candidate equals the current bio (duplicates in UserBio): it is
                // already a default bio — never fall back to writing an empty one.
                var pick = this.GetRandomBio(defaultBios);
                if (pick is null) return BioPublishResult.Unchanged;
                return await this.ChangeUserBioAsync(pick, kind, expectedGeneration).ConfigureAwait(false);
        }
    }

    /// <summary>Used by tests: blocks the write path for a duration without any network.</summary>
    internal void SuspendWritesFor(TimeSpan duration)
    {
        lock (this._authStateLock)
        {
            this._authBlockedUntil = DateTime.UtcNow + duration;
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
                AppStatusDetector.LooksLikeAppStatus(status, this._config.Entries))
            {
                await this.SetUserDefaultBioAsync(BioUpdateKind.Manual);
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
        // Same FLOOD_WAIT pre-check as the write path: no profile read during a ban.
        lock (this._authStateLock)
        {
            if (DateTime.UtcNow < this._authBlockedUntil) return null;
        }

        try
        {
            // Auth guard lives inside the production adapter (throws when unauthenticated);
            // test doubles serve their own live value without any session.
            return await this.Bio.GetBioAsync();
        }
        catch (RpcException ex) when (ex.Code == 420)
        {
            var waitSeconds = ExtractWaitTime(ex);
            lock (this._authStateLock)
            {
                this._authBlockedUntil = DateTime.UtcNow.AddSeconds(waitSeconds);
            }

            Utils.WriteLine($"FLOOD_WAIT when reading the bio: blocked for {waitSeconds} seconds.");
            return null;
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
        this._telegramClient?.Dispose();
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
