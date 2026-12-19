namespace TelegramMusicStatus.Services;

/// <summary>
///     Who initiated a bio write. Determines which validation rules apply inside the
///     single write decision point (<c>ChangeUserBioAsync</c>): automatic publications are
///     rejected while paused/shutting down, manual and restore writes are cause-driven
///     and are governed only by the generation check.
/// </summary>
public enum BioUpdateKind
{
    /// <summary>Track/template publications from the polling loop.</summary>
    Automatic,

    /// <summary>Command-driven writes (/setbio).</summary>
    Manual,

    /// <summary>Restore writes (pause/shutdown/idle-restore).</summary>
    Restore
}

/// <summary>
///     The typed outcome of a bio publication. Replaces the old ambiguous bool:
///     callers can now distinguish a confirmed write from a discarded, rate-limited or
///     failed one, and no caller ever has to guess whether Telegram was contacted.
/// </summary>
public enum BioPublishResult
{
    /// <summary>The bio was written to Telegram and confirmed by the API.</summary>
    Updated,

    /// <summary>The live bio already equals the requested value; no write was attempted.</summary>
    Unchanged,

    /// <summary>Discarded before the write: pause/shutdown invalidated this kind, or the
    /// captured generation is stale (a control command ran meanwhile). No network call.</summary>
    Superseded,

    /// <summary>The Telegram account is blocked by FLOOD_WAIT; no network call was made
    /// (or the API itself rejected the request with 420).</summary>
    RateLimited,

    /// <summary>The write was attempted and failed with a Telegram/network error.
    /// Nothing was confirmed changed.</summary>
    Failed
}
