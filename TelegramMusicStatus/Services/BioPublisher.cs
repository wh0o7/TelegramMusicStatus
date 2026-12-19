namespace TelegramMusicStatus.Services;

/// <summary>
///     Convenience front-end over the single write decision point
///     (<c>TelegramStatusService.ChangeUserBioAsync</c>), where all pause/shutdown/generation
///     validation now lives. This class only maps "automatic" vs "manual" intent to the
///     right <see cref="BioUpdateKind" /> — it deliberately contains no checks of its own,
///     so there is exactly one place that decides whether a bio write may proceed.
/// </summary>
public sealed class BioPublisher
{
    private readonly ITelegramStatusService _telegram;

    public BioPublisher(ITelegramStatusService telegram)
    {
        this._telegram = telegram;
    }

    /// <summary>
    ///     Publishes an automatically produced bio with the generation captured when the
    ///     producing decision was made. Stale generations and pause/shutdown states return
    ///     <see cref="BioPublishResult.Superseded" /> without touching Telegram.
    /// </summary>
    public Task<BioPublishResult> PublishAutoAsync(string? bio, int expectedGeneration)
    {
        return this._telegram.ChangeUserBioAsync(bio, BioUpdateKind.Automatic, expectedGeneration);
    }

    /// <summary>
    ///     Publishes a command-driven bio (/setbio): allowed while paused (the caller pauses
    ///     first), rejected only at shutdown, no generation attached.
    /// </summary>
    public Task<BioPublishResult> PublishManualAsync(string? bio)
    {
        return this._telegram.ChangeUserBioAsync(bio, BioUpdateKind.Manual);
    }
}
