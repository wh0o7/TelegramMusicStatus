namespace TelegramMusicStatus.Services;

/// <summary>
///     The single gate in front of every automatic bio publication. It enforces the race
///     rules in one place: no writes while shutting down, no writes during a manual pause,
///     and a generation check right before the Telegram call so work started under an older
///     configuration or pause state is discarded instead of published. Manual/command-driven
///     writes (setbio, pause-restore, shutdown-restore) go through
///     <see cref="PublishManualAsync" />, which bypasses the pause and shutdown gates.
/// </summary>
public sealed class BioPublisher
{
    private readonly ITelegramStatusService _telegram;
    private readonly AppState _state;

    public BioPublisher(ITelegramStatusService telegram, AppState state)
    {
        this._telegram = telegram;
        this._state = state;
    }

    /// <summary>
    ///     Publishes an automatically produced bio if the captured <paramref name="expectedGeneration" />
    ///     is still current and no pause/shutdown happened meanwhile. Returns whether the
    ///     value is confirmed live.
    /// </summary>
    public async Task<bool> PublishAutoAsync(string? bio, int expectedGeneration)
    {
        if (this._state.IsShuttingDown || this._state.ManualPause) return false;
        if (expectedGeneration != this._state.Generation) return false; // stale — discard
        return await this._telegram.ChangeUserBio(bio).ConfigureAwait(false);
    }

    /// <summary>
    ///     Publishes a command- or shutdown-driven bio (manual /setbio, pause/shutdown
    ///     restore). Bypasses the pause and generation gates by design; the shutdown flag is
    ///     also bypassed because shutdown restore runs after it is set.
    /// </summary>
    public Task<bool> PublishManualAsync(string? bio)
    {
        return this._telegram.ChangeUserBio(bio);
    }
}
