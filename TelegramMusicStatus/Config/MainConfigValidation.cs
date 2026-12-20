namespace TelegramMusicStatus.Config;

/// <summary>Result of configuration validation: fatal errors versus non-fatal warnings.</summary>
public sealed record ValidationResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public static readonly ValidationResult Ok = new(Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>
///     Central validation for startup and /reload. Critical problems (missing required
///     sections) are <c>Errors</c> — the caller keeps the previous settings and does not
///     start (startup) or rejects the reload. Everything out of range or merely suboptimal
///     is a <c>Warnings</c> entry: the application still runs with a safe fallback.
///     Configs from older versions without the new optional sections validate cleanly.
/// </summary>
public static class MainConfigValidation
{
    /// <summary>Default idle window (seconds) used when RestoreBio is absent from the config.</summary>
    public const int DefaultIdleSeconds = 300;

    public static readonly string[] KnownTemplateVariables =
    {
        "artist", "title", "album", "source", "source_icon", "duration", "original_bio", "indicator"
    };

    /// <summary>
    ///     Spotify is tracked only with a complete configuration: the app section plus a token
    ///     or a token response (the service cannot be constructed otherwise).
    /// </summary>
    public static bool IsSpotifyEnabled(MainConfig config)
    {
        return config.SpotifyApp is not null && config.SpotifyAccount is { } account &&
               (!string.IsNullOrEmpty(account.BearerToken) || account.Response is not null);
    }

    public static ValidationResult Validate(MainConfig? config)
    {
        if (config is null)
            return new ValidationResult(
                new[] { "Config file does not contain a JSON object." },
                Array.Empty<string>());

        var errors = new List<string>();
        var warnings = new List<string>();

        // --- critical: required sections -------------------------------------
        if (config.TelegramAccount is null)
            errors.Add("TelegramAccount section is missing (required).");
        else
        {
            if (string.IsNullOrWhiteSpace(config.TelegramAccount.ApiId))
                errors.Add("TelegramAccount.ApiId is missing (required).");
            if (string.IsNullOrWhiteSpace(config.TelegramAccount.ApiHash))
                errors.Add("TelegramAccount.ApiHash is missing (required).");
            if (string.IsNullOrWhiteSpace(config.TelegramAccount.PhoneNumber))
                errors.Add("TelegramAccount.PhoneNumber is missing (required).");
        }

        if (config.Settings is null)
            errors.Add("Settings section is missing (required).");

        // Spotify requires an app (client id/secret) plus some way to authenticate.
        if (config.SpotifyApp is null)
            warnings.Add("SpotifyApp is not configured — Spotify playback tracking is disabled.");
        else if (config.SpotifyAccount is null)
            warnings.Add("SpotifyAccount is not configured — Spotify playback tracking is disabled.");
        else if (string.IsNullOrEmpty(config.SpotifyAccount.BearerToken)
                 && config.SpotifyAccount.Response is null
                 && string.IsNullOrWhiteSpace(config.SpotifyApp.ClientId))
            errors.Add("Spotify is configured without credentials (SpotifyAccount has no token/response and SpotifyApp.ClientId is empty).");
        else if (!IsSpotifyEnabled(config))
            warnings.Add("SpotifyAccount has neither BearerToken nor Response — Spotify playback tracking is disabled " +
                         "(run SpotifyBearerTokenGetter).");

        if (config.LastFmApi is null)
            warnings.Add("LastFmApi is not configured — Last.fm tracking is disabled.");

        if (config.YandexMusicAccount is null)
            warnings.Add("YandexMusicAccount is not configured — Yandex Music tracking is disabled.");

        // --- bot owner (see spec: commands disabled, app keeps working) -------
        if (config.Bot is not null && !string.IsNullOrWhiteSpace(config.Bot.Token))
        {
            var owner = config.Bot.OwnerUserId ?? config.Bot.ChatId;
            if (owner is null)
                warnings.Add(
                    "Bot.Token is set but OwnerUserId is missing — management commands are disabled. " +
                    "Set Bot.OwnerUserId to your Telegram user id.");
            else if (owner <= 0)
                warnings.Add(
                    "Bot.OwnerUserId is invalid (must be a positive Telegram user id) — management commands are disabled.");
        }

        if (config.Bot is not null && !Services.BotText.IsKnown(config.Bot.Language))
            warnings.Add($"Bot.Language \"{config.Bot.Language}\" is not supported (use \"en\" or \"ru\") — using English.");

        // --- intervals: warn + apply safe fallback (never crash) --------------
        // Interval/WaitInterval are whole seconds; allowed ranges match ApplicationHost.
        if (config.Settings is not null)
        {
            if (config.Settings.Interval is < 10 or > 300)
                warnings.Add(
                    $"Settings.Interval={config.Settings.Interval} is outside the allowed 10-300 range; using 30s.");
            if (config.Settings.WaitInterval is < 20 or > 600)
                warnings.Add(
                    $"Settings.WaitInterval={config.Settings.WaitInterval} is outside the allowed 20-600 range; using twice the polling interval.");
        }

        // --- publish delay ----------------------------------------------------
        if (config.AllowNonAtomicConfigWrites)
            warnings.Add(
                "AllowNonAtomicConfigWrites is enabled — config writes fall back to a non-atomic in-place " +
                "overwrite when the atomic rename fails (a concurrent writer may lose its change). " +
                "Prefer mounting the config directory as a Docker volume and disabling this flag.");

        if (config.PublishDelaySeconds < 0)
            warnings.Add("PublishDelaySeconds is negative — using 0 (publish immediately).");
        else if (config.PublishDelaySeconds > 3600)
            warnings.Add("PublishDelaySeconds above 3600 is unusual — the value is applied as configured.");
        else if (config.PublishDelaySeconds > 0
                 && config.Settings is not null
                 && config.Settings.Interval is >= 10 and <= 300
                 && config.Settings.Interval < config.PublishDelaySeconds)
            warnings.Add(
                "PublishDelaySeconds exceeds Settings.Interval — in normal mode the delayed publish may only happen after an extra poll cycle.");

        // --- restore bio ------------------------------------------------------
        if (config.RestoreBio is not null)
        {
            if (config.RestoreBio.AfterIdleSeconds < 0 || config.RestoreBio.AfterIdleSeconds > 86400)
                warnings.Add(
                    $"RestoreBio.AfterIdleSeconds {config.RestoreBio.AfterIdleSeconds} is out of the 0..86400 range — using the default {DefaultIdleSeconds}.");
        }

        // --- bio templates ----------------------------------------------------
        ValidateTemplate(warnings, "BioTemplates.Playing", config.BioTemplates?.Playing);
        ValidateTemplate(warnings, "BioTemplates.Paused", config.BioTemplates?.Paused);
        ValidateTemplate(warnings, "BioTemplates.Idle", config.BioTemplates?.Idle);

        return new ValidationResult(errors, warnings);
    }

    /// <summary>Idle window in seconds, clamped to a sane range (used when the section is absent).</summary>
    public static int IdleThresholdSeconds(MainConfig? config)
    {
        var raw = config?.RestoreBio?.AfterIdleSeconds ?? DefaultIdleSeconds;
        return raw is < 0 or > 86400 ? DefaultIdleSeconds : raw;
    }

    private static void ValidateTemplate(List<string> warnings, string name, string? template)
    {
        if (template is null)
            return; // absent → legacy behaviour for that state

        if (string.IsNullOrWhiteSpace(template))
        {
            warnings.Add($"{name} is empty — the legacy format is used for this state.");
            return;
        }

        foreach (var variable in FindUnknownVariables(template))
            warnings.Add($"{name} contains unknown variable {{{variable}}} — it is left as-is in the published bio.");
    }

    /// <summary>Returns placeholders in a template that are not part of the known variable set.</summary>
    public static IReadOnlyList<string> FindUnknownVariables(string template)
    {
        var known = new HashSet<string>(KnownTemplateVariables, StringComparer.Ordinal);
        var unknown = new List<string>();

        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(template, @"\{([^{}]*)\}"))
        {
            var name = match.Groups[1].Value;
            if (!known.Contains(name) && !unknown.Contains(name))
                unknown.Add(name);
        }

        return unknown;
    }
}
