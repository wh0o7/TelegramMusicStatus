using TelegramMusicStatus.Config;

namespace TelegramMusicStatus.Services;

/// <summary>Language of the control bot's messages (console logs stay English).</summary>
public enum BotLanguage
{
    En,
    Ru
}

/// <summary>
///     Bot localization: the default comes from <c>Bot.Language</c> in config.json ("en" when
///     absent or unknown); <c>/lang</c> changes it at runtime. Texts live next to their use
///     as en/ru pairs (<see cref="Pick" />), so a translation can never go missing.
/// </summary>
public static class BotText
{
    /// <summary>Lenient parse for config values: anything but a Russian code means English.</summary>
    public static BotLanguage Parse(string? code)
    {
        return TryParse(code, out var language) ? language : BotLanguage.En;
    }

    /// <summary>Strict parse for user input: "en"/"english" or "ru"/"russian"/"русский" (any case).</summary>
    public static bool TryParse(string? code, out BotLanguage language)
    {
        switch (code?.Trim().ToLowerInvariant())
        {
            case "en":
            case "eng":
            case "english":
            case "английский":
                language = BotLanguage.En;
                return true;
            case "ru":
            case "rus":
            case "russian":
            case "русский":
                language = BotLanguage.Ru;
                return true;
            default:
                language = BotLanguage.En;
                return false;
        }
    }

    /// <summary>Whether a configured value is a known language code (empty/absent counts as known).</summary>
    public static bool IsKnown(string? code)
    {
        return string.IsNullOrWhiteSpace(code) || TryParse(code, out _);
    }

    public static string Code(BotLanguage language)
    {
        return language == BotLanguage.Ru ? "ru" : "en";
    }

    public static string DisplayName(BotLanguage language)
    {
        return language == BotLanguage.Ru ? "🇷🇺 Русский" : "🇬🇧 English";
    }

    /// <summary>
    ///     Effective language: a runtime override (set only when <c>/lang</c> could not be
    ///     saved to config.json) wins, otherwise the configured default.
    /// </summary>
    public static BotLanguage Effective(AppState? state, MainConfig? entries)
    {
        return state?.LanguageOverride ?? Parse(entries?.Bot?.Language);
    }

    /// <summary>Chooses the text for <paramref name="language" />.</summary>
    public static string Pick(BotLanguage language, string en, string ru)
    {
        return language == BotLanguage.Ru ? ru : en;
    }
}
