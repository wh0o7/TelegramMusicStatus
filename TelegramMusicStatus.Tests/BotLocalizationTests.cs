using SharedConfig;
using Microsoft.Extensions.Time.Testing;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Bot localization (en/ru): config default, runtime override, /lang persistence and the
///     translated card, menu and help. No Telegram network involved.
/// </summary>
public class BotLocalizationTests : IDisposable
{
    private static readonly TrackCardSnapshot Snapshot = new(
        new TrackInfo("Paper Boats", "Test Artist", "Harbor", TimeSpan.FromSeconds(185), "sp1",
            "https://open.spotify.com/track/sp1"),
        "Spotify", TrackCardStatus.Playing);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "tms-lang-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this._directory)) Directory.Delete(this._directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    [Theory]
    [InlineData("ru", BotLanguage.Ru)]
    [InlineData(" RU ", BotLanguage.Ru)]
    [InlineData("русский", BotLanguage.Ru)]
    [InlineData("en", BotLanguage.En)]
    [InlineData("English", BotLanguage.En)]
    public void TryParse_AcceptsCodesAndNames(string input, BotLanguage expected)
    {
        Assert.True(BotText.TryParse(input, out var language));
        Assert.Equal(expected, language);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("de")]
    public void Parse_DefaultsToEnglish(string? input)
    {
        Assert.Equal(BotLanguage.En, BotText.Parse(input));
        Assert.False(BotText.TryParse(input, out _));
    }

    [Fact]
    public void Effective_ConfigDefault_RuntimeOverrideWins()
    {
        var entries = TestConfig.Basic("""
            "Bot": { "Token": "t", "OwnerUserId": 1, "Language": "ru" }
            """);
        var state = new AppState(new FakeTimeProvider());

        Assert.Equal(BotLanguage.En, BotText.Effective(state, TestConfig.Basic())); // no setting → en
        Assert.Equal(BotLanguage.Ru, BotText.Effective(state, entries));

        state.LanguageOverride = BotLanguage.En;
        Assert.Equal(BotLanguage.En, BotText.Effective(state, entries));

        state.LanguageOverride = null;
        Assert.Equal(BotLanguage.Ru, BotText.Effective(state, entries));
    }

    [Fact]
    public void Validation_WarnsAboutUnknownLanguage()
    {
        var bad = TestConfig.Basic("""
            "Bot": { "Token": "t", "OwnerUserId": 1, "Language": "de" }
            """);
        var good = TestConfig.Basic("""
            "Bot": { "Token": "t", "OwnerUserId": 1, "Language": "ru" }
            """);

        Assert.Contains(MainConfigValidation.Validate(bad).Warnings, w => w.Contains("Bot.Language"));
        Assert.DoesNotContain(MainConfigValidation.Validate(good).Warnings, w => w.Contains("Bot.Language"));
    }

    [Fact]
    public async Task SaveLanguage_PersistsAndReloads_KeepingOtherBotSettings()
    {
        Directory.CreateDirectory(this._directory);
        var path = Path.Combine(this._directory, "config.json");
        await File.WriteAllTextAsync(path, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": true, "Interval": 30, "WaitInterval": 90 },
              "Bot": { "Token": "t", "OwnerUserId": 42, "NotifyOnStateChange": false }
            }
            """);
        var store = new ConfigStore(path);
        var config = new Config<MainConfig>(TestConfig.Basic());

        await ApplicationHost.SaveLanguageAsync(store, BotLanguage.Ru);
        var outcome = await ConfigReloadPipeline.ApplyAsync(store, config);

        Assert.True(outcome.Applied);
        Assert.Equal("ru", config.Entries.Bot!.Language);
        Assert.Equal(42, config.Entries.Bot.OwnerUserId);
        Assert.False(config.Entries.Bot.NotifyOnStateChange);
        Assert.Equal(BotLanguage.Ru, BotText.Effective(null, config.Entries));
    }

    [Fact]
    public void Card_IsTranslated_EnglishStaysTheDefault()
    {
        Assert.StartsWith("▶️ Now playing (Spotify)", CurrentTrackCard.FormatSummary(Snapshot));
        Assert.StartsWith("▶️ Сейчас играет (Spotify)", CurrentTrackCard.FormatSummary(Snapshot, BotLanguage.Ru));

        var info = CurrentTrackCard.FormatInfo(Snapshot, BotLanguage.Ru);
        Assert.Contains("Название: Paper Boats", info);
        Assert.Contains("Исполнитель: Test Artist", info);
        Assert.Contains("Альбом: Harbor", info);
        Assert.Contains("Длительность: 3:05", info);

        var notFound = Assert.Single(CurrentTrackCard.FormatLyricsText(Snapshot, LyricsResult.NotFound, BotLanguage.Ru));
        Assert.Contains("На LRCLIB нет текста", notFound);
        Assert.Contains("https://genius.com/search?q=", notFound);
    }

    [Fact]
    public void Keyboard_LabelsAreTranslated_CallbackDataIsNot()
    {
        var en = CurrentTrackCard.BuildKeyboard(7).InlineKeyboard.SelectMany(r => r).ToList();
        var ru = CurrentTrackCard.BuildKeyboard(7, BotLanguage.Ru).InlineKeyboard.SelectMany(r => r).ToList();

        Assert.Equal(en.Select(b => b.CallbackData), ru.Select(b => b.CallbackData));
        Assert.Contains(ru, b => b.Text == "📝 Текст");
        Assert.Contains(ru, b => b.Text == "🔄 Обновить");
    }

    [Fact]
    public void MenuAndHelp_ExistInBothLanguages_WithLangCommand()
    {
        var en = TelegramBotService.MenuCommands(BotLanguage.En);
        var ru = TelegramBotService.MenuCommands(BotLanguage.Ru);

        Assert.Equal(en.Select(c => c.Command), ru.Select(c => c.Command));
        Assert.Contains(en, c => c.Command == "lang");
        Assert.All(ru.Zip(en), pair => Assert.NotEqual(pair.First.Description, pair.Second.Description));

        Assert.Contains("/lang", TelegramBotService.HelpText(BotLanguage.En));
        Assert.Contains("/lang", TelegramBotService.HelpText(BotLanguage.Ru));
        Assert.StartsWith("Команды:", TelegramBotService.HelpText(BotLanguage.Ru));
    }

    [Fact]
    public void LanguageKeyboard_OffersBothLanguages()
    {
        var buttons = TelegramBotService.LanguageKeyboard().InlineKeyboard.SelectMany(r => r).ToList();

        Assert.Equal(["lang:en", "lang:ru"], buttons.Select(b => b.CallbackData));
    }
}
