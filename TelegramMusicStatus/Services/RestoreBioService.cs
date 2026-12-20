using System.Text.Json.Nodes;
using SharedConfig;
using TelegramMusicStatus.Config;

namespace TelegramMusicStatus.Services;

/// <summary>Result of a restore attempt (see <see cref="RestoreBioService.TryRestoreAsync" />).</summary>
public enum RestoreOutcome
{
    /// <summary>Nothing to do right now (window not passed, attempts exhausted, feature off).</summary>
    NotDue,

    /// <summary>The original bio was written and confirmed.</summary>
    Done,

    /// <summary>The live bio already equals the original — no write needed.</summary>
    AlreadyDone,

    /// <summary>The live bio differs from the last value the app set (manual change) — do not touch it.</summary>
    UserModified,

    /// <summary>The live bio could not be read (unknown) — restore aborted for safety.</summary>
    Unavailable
}

/// <summary>
///     Restores the user's original bio after the idle window, on /pause and on shutdown
///     (all optional, off by default). The original is captured once, before the first
///     automatic publication, and persisted in a small state file (<c>./bio-state.json</c>,
///     no secrets) bound to the Telegram account id. The guard is strict: a restore only
///     happens while the live bio still equals the last value this app set; anything else is
///     a manual change and is left alone. Attempts are bounded and FLOOD_WAIT-aware (a failed
///     attempt is retried at most <see cref="MaxRestoreAttempts" /> times per playing episode).
/// </summary>
public sealed class RestoreBioService
{
    internal const string StateFileName = "./bio-state.json";
    internal const int MaxRestoreAttempts = 3;

    private readonly ITelegramStatusService _telegram;
    private readonly IConfig<MainConfig> _config;
    private readonly AppState _state;
    private readonly string _stateFilePath;

    private ConfigStore? _stateStore;
    private bool _stateLoaded;
    private bool _hasOriginal;
    private string? _originalBio;
    private string? _lastSetBio;
    private DateTime? _lastPlayingAtUtc;
    private bool _sawPlayingThisSession;
    private bool _captureGivenUp;
    private bool _restoreBlocked;
    private int _restoreAttempts;
    private bool _wasPlaying;
    private int _captureReadFailures;
    internal const int MaxCaptureReadFailures = 3;

    public RestoreBioService(ITelegramStatusService telegram, IConfig<MainConfig> config, AppState state,
        string? stateFilePath = null)
    {
        this._telegram = telegram;
        this._config = config;
        this._state = state;
        this._stateFilePath = stateFilePath ?? StateFileName;
        this._telegram.BioChanged += this.OnBioChangedAsync;
    }

    /// <summary>Feature switch, read live so /reload can enable or disable it.</summary>
    public bool Enabled => this._config.Entries.RestoreBio?.Enabled == true;

    /// <summary>Idle window (seconds) used by both restore and the Idle template.</summary>
    public int IdleThresholdSeconds => MainConfigValidation.IdleThresholdSeconds(this._config.Entries);

    /// <summary>Original bio for templates; null when no original was captured.</summary>
    public string? OriginalBioForTemplate => this._hasOriginal ? this._originalBio ?? "" : null;

    /// <summary>
    ///     Captures the original from an already-read live bio. Wired by the host into the
    ///     Telegram service so the capture happens before any write (SaveCurrentBio may set
    ///     a default bio). Safe to call multiple times; a persisted original always wins.
    /// </summary>
    public async Task CaptureFromAsync(string live)
    {
        if (!this.Enabled || this._captureGivenUp) return;
        await this.EnsureStateAsync();
        if (this._stateStore is null || this._hasOriginal) return;
        await this.TryCaptureAsync(live);
    }

    /// <summary>
    ///     Loads persisted state (feature on), captures the original if still missing and
    ///     attempts a startup restore when safe (crash recovery).
    /// </summary>
    public async Task InitializeAsync()
    {
        if (!this.Enabled) return; // disabled by default: no file I/O, no profile reads

        await this.EnsureStateAsync();

        if (!this._hasOriginal && !this._captureGivenUp)
        {
            var live = await this._telegram.GetUserBioAsync();
            if (live is not null)
                await this.TryCaptureAsync(live);
            else if (this._telegram.UserId != 0)
            {
                this.NoteCaptureReadFailed();
            }
            else
            {
                // Not logged in yet (FLOOD_WAIT/network at startup): retried after login.
                Utils.WriteLine("RestoreBio: Telegram is not authenticated yet — original capture postponed.");
            }
        }

        // Bootstrap the idle clock so in-session and restart-based windows agree.
        if (this._lastPlayingAtUtc is not null && !this._sawPlayingThisSession)
        {
            var behind = this._state.Time.GetUtcNow() - this._lastPlayingAtUtc.Value;
            if (behind > TimeSpan.Zero)
            {
                var ticks = (long)(behind.TotalSeconds * this._state.Time.TimestampFrequency);
                this._state.LastPlayingTimestamp = this._state.Time.GetTimestamp() - ticks;
            }
        }

        if (this._hasOriginal && this._lastSetBio is not null && !SameBio(this._lastSetBio, this._originalBio))
        {
            var outcome = await this.TryRestoreAsync();
            Utils.WriteLine($"Startup bio restore: {outcome}.");
        }
    }

    /// <summary>Called by the host when a tick observed playing — resets restore attempts.</summary>
    public void NotePlaying()
    {
        this._state.LastPlayingTimestamp = this._state.Time.GetTimestamp();
        this._lastPlayingAtUtc = this._state.Time.GetUtcNow().UtcDateTime;
        this._sawPlayingThisSession = true;
        this._restoreAttempts = 0;
        this._restoreBlocked = false;
        this._wasPlaying = true;
    }

    /// <summary>Called by the host when playback stopped — persists the idle reference once.</summary>
    public async Task NoteStoppedAsync()
    {
        if (!this._wasPlaying) return;
        this._wasPlaying = false;
        this._lastPlayingAtUtc = this._state.Time.GetUtcNow().UtcDateTime;
        if (!this.Enabled) return;
        await this.PersistStateAsync();
    }

    /// <summary>
    ///     Attempts the guarded restore. The live bio is only read once the window has passed
    ///     (no profile fetch per polling tick). <paramref name="ignoreIdleWindow" /> is used
    ///     by /pause and shutdown, which restore immediately.
    /// </summary>
    public async Task<RestoreOutcome> TryRestoreAsync(bool ignoreIdleWindow = false,
        int? expectedGeneration = null)
    {
        if (!this.Enabled) return RestoreOutcome.NotDue;

        // Capture the generation before any network work: a /setbio, /resume, /reload or
        // shutdown during the guard-read or the write itself invalidates this attempt
        // (the write re-validates it inside the single decision point). A caller that made
        // its decision earlier (the polling tick) passes the generation of that decision.
        var generation = expectedGeneration ?? this._state.Generation;
        if (generation != this._state.Generation) return RestoreOutcome.NotDue;

        // State loading is deferred until the account is known (see EnsureStateAsync).
        await this.EnsureStateAsync();

        // The feature may have been enabled later via /reload: capture on first use
        // (a single profile read, not one per tick; a failed read gives up for the session).
        if (!this._hasOriginal && !this._captureGivenUp)
        {
            var captured = await this._telegram.GetUserBioAsync();
            if (captured is null)
            {
                // Give up only for an authenticated session; unauthenticated reads cost no
                // network (the adapter refuses them) and are retried once logged in.
                if (this._telegram.UserId != 0) this.NoteCaptureReadFailed();
                return RestoreOutcome.Unavailable;
            }

            await this.TryCaptureAsync(captured);
            if (!this._hasOriginal) return RestoreOutcome.NotDue;
        }

        if (this._stateStore is null) return RestoreOutcome.Unavailable;
        if (this._lastSetBio is null) return RestoreOutcome.NotDue; // app never wrote a bio
        if (this._restoreBlocked) return RestoreOutcome.UserModified;

        // Already restored (last set == original): nothing to do, no network.
        if (SameBio(this._lastSetBio, this._originalBio))
            return RestoreOutcome.AlreadyDone;

        if (!ignoreIdleWindow && this.IdleFor() < TimeSpan.FromSeconds(this.IdleThresholdSeconds))
            return RestoreOutcome.NotDue;

        if (this._restoreAttempts >= MaxRestoreAttempts)
            return RestoreOutcome.NotDue;

        // Strict guard: only restore over a bio we know we wrote ourselves.
        var live = await this._telegram.GetUserBioAsync();
        if (live is null) return RestoreOutcome.Unavailable;
        if (!SameBio(live, this._lastSetBio))
        {
            this._restoreBlocked = true;
            Utils.WriteLine("RestoreBio: the bio was changed manually — automatic restore is skipped.");
            return RestoreOutcome.UserModified;
        }

        // Typed result: only a real failed attempt consumes the per-episode budget.
        // Superseded (a newer command won) and RateLimited (no request went out) do not —
        // the episode is still healthy and will simply be evaluated again next tick.
        var result = await this._telegram.ChangeUserBioAsync(this._originalBio, BioUpdateKind.Restore,
            generation);
        switch (result)
        {
            case BioPublishResult.Updated:
                Utils.WriteLine("RestoreBio: original bio restored.");
                return RestoreOutcome.Done;
            case BioPublishResult.Unchanged:
                return RestoreOutcome.AlreadyDone;
            case BioPublishResult.Superseded:
                Utils.WriteLine("RestoreBio: restore superseded by a newer command — not counted.");
                return RestoreOutcome.NotDue;
            case BioPublishResult.RateLimited:
                Utils.WriteLine("RestoreBio: Telegram rate limit — no request sent, not counted.");
                return RestoreOutcome.NotDue;
            default:
                this._restoreAttempts++;
                Utils.WriteLine(
                    $"RestoreBio: restore attempt {this._restoreAttempts}/{MaxRestoreAttempts} failed (Telegram error).");
                return RestoreOutcome.NotDue;
        }
    }

    /// <summary>
    ///     A failed read (network, FLOOD_WAIT block) is retried on later evaluations; only
    ///     <see cref="MaxCaptureReadFailures" /> failures in a session give the capture up.
    /// </summary>
    private void NoteCaptureReadFailed()
    {
        if (++this._captureReadFailures < MaxCaptureReadFailures) return;
        this._captureGivenUp = true;
        Utils.WriteLine("RestoreBio: could not read the current bio — original not captured this session.");
    }

    private TimeSpan IdleFor()
    {
        if (this._lastPlayingAtUtc is not null && !this._sawPlayingThisSession)
        {
            var persisted = this._state.Time.GetUtcNow() - this._lastPlayingAtUtc.Value;
            return persisted > TimeSpan.Zero ? persisted : TimeSpan.Zero;
        }

        return this._state.Time.GetElapsedTime(this._state.LastPlayingTimestamp);
    }

    private async Task TryCaptureAsync(string live)
    {
        if (this._lastSetBio is not null && SameBio(live, this._lastSetBio))
        {
            // A late capture (login happened after the app already wrote a status) would
            // read the app's own output — never take that as the user's original.
            this._captureGivenUp = true;
            Utils.WriteLine(
                "RestoreBio: the current bio was written by this app — not saving it as the original.");
            return;
        }

        if (Utils.IsValidTrackInfoFormat(live, this._config.Entries.PlayingIndicator))
        {
            // Leftover track status from a previous run: never save it as "original".
            this._captureGivenUp = true;
            Utils.WriteLine(
                "RestoreBio: the current bio looks like a leftover track status — not saving it as the original.");
            return;
        }

        this._hasOriginal = true;
        this._originalBio = live; // "" (empty about) is a legitimate original
        await this.PersistStateAsync();
        Utils.WriteLine("RestoreBio: original bio captured.");
    }

    private async Task EnsureStateAsync()
    {
        if (this._stateLoaded) return;
        if (!this.Enabled) return; // retried later if /reload enables the feature
        // Unknown account (not logged in yet): loading now would skip the account-mismatch
        // check and could adopt another account's baseline — retried once logged in.
        if (this._telegram.UserId == 0) return;
        this._stateLoaded = true;

        this._stateStore = new ConfigStore(this._stateFilePath);
        if (!File.Exists(this._stateStore.FilePath)) return;

        try
        {
            var doc = await this._stateStore.ReadAsync();
            this.RestoreFromState(doc); // may null the store on account mismatch
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A corrupt/hand-edited state file must never break startup: keep it untouched
            // and continue without persisted restore data.
            Utils.WriteLine($"RestoreBio: state file is unreadable ({ex.Message}) — ignoring it.");
            this._stateStore = null;
        }
    }

    private void RestoreFromState(JsonObject doc)
    {
        var accountId = doc["AccountId"]?.GetValue<long>() ?? 0;
        if (accountId != 0 && this._telegram.UserId != 0 && accountId != this._telegram.UserId)
        {
            Utils.WriteLine(
                $"RestoreBio: state file belongs to Telegram account {accountId}, current is {this._telegram.UserId} — ignored.");
            this._stateStore = null; // never overwrite another account's baseline
            return;
        }

        if (doc["OriginalBio"] is JsonValue original && original.TryGetValue<string>(out var originalText))
        {
            this._hasOriginal = true;
            this._originalBio = originalText;
        }

        if (doc["LastSet"] is JsonValue lastSet && lastSet.TryGetValue<string>(out var lastSetText))
            this._lastSetBio = lastSetText;

        if (doc["LastPlayingAt"] is JsonValue playingAt && playingAt.TryGetValue<long>(out var atMs))
            this._lastPlayingAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(atMs).UtcDateTime;
    }

    private async Task OnBioChangedAsync(string? bio)
    {
        // Load persisted state first: a deferred first load (login happened later) must not
        // replace this session's write with the stale LastSet from the file.
        await this.EnsureStateAsync();

        // Every successful write is remembered as "the app set this" — the restore guard
        // compares the live bio against exactly this value. File persistence is skipped
        // while the feature is off (zero footprint by default).
        this._lastSetBio = bio ?? "";
        if (this.Enabled) await this.PersistStateAsync();
    }

    private async Task PersistStateAsync()
    {
        if (!this.Enabled) return;
        await this.EnsureStateAsync();
        if (this._stateStore is null) return;

        var accountId = this._telegram.UserId;
        var lastPlayingAt = this._lastPlayingAtUtc;
        var original = this._originalBio;
        var hasOriginal = this._hasOriginal;
        var lastSet = this._lastSetBio;

        try
        {
            await this._stateStore.PatchAsync(doc =>
            {
                if (accountId != 0) doc["AccountId"] = accountId;
                if (hasOriginal) doc["OriginalBio"] = original ?? "";
                if (lastSet is not null) doc["LastSet"] = lastSet;
                if (lastPlayingAt is not null)
                    doc["LastPlayingAt"] = new DateTimeOffset(lastPlayingAt.Value).ToUnixTimeMilliseconds();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Persistence is best-effort: a read-only directory or a failed replace must not
            // abort startup or a tick — in-memory state keeps working for this session.
            Utils.WriteLine($"RestoreBio: could not save {this._stateFilePath} ({ex.Message}).");
        }
    }

    private static bool SameBio(string? a, string? b)
    {
        // Telegram stores null and "" as the same empty about field.
        return string.Equals(a ?? "", b ?? "", StringComparison.Ordinal);
    }
}
