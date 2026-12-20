using System.Text.Json;
using TelegramMusicStatus.Config;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Backward compatibility of the config model: old configs (without the new optional
///     sections) deserialize and validate cleanly; new sections bind by their documented names.
/// </summary>
public class MainConfigTests
{
    [Fact]
    public void MainConfig_DeserializesBotSection_AndDefaultsWhenAbsent()
    {
        var withBot = JsonSerializer.Deserialize<MainConfig>(
            """{"Bot":{"Token":"123:abc","ChatId":777,"NotifyOnStateChange":false}}""")!;
        Assert.NotNull(withBot.Bot);
        Assert.Equal("123:abc", withBot.Bot!.Token);
        Assert.Equal(777, withBot.Bot.ChatId);
        Assert.False(withBot.Bot.NotifyOnStateChange);

        var withoutBot = JsonSerializer.Deserialize<MainConfig>(
            """{"Settings":{"IsDeployed":true,"IsDefaultBioOnPause":true,"Interval":30,"WaitInterval":90}}""")!;
        Assert.Null(withoutBot.Bot);

        var tokenOnly = JsonSerializer.Deserialize<MainConfig>("""{"Bot":{"Token":"123:abc"}}""")!;
        Assert.NotNull(tokenOnly.Bot);
        Assert.Null(tokenOnly.Bot!.ChatId);
        Assert.Null(tokenOnly.Bot.OwnerUserId);
        Assert.True(tokenOnly.Bot.NotifyOnStateChange);
    }

    [Fact]
    public void MainConfig_OwnerUserId_BindsFromJson()
    {
        var config = JsonSerializer.Deserialize<MainConfig>(
            """{"Bot":{"Token":"t","OwnerUserId":987654321}}""")!;
        Assert.Equal(987654321, config.Bot!.OwnerUserId);
    }

    [Fact]
    public void MainConfig_NewSections_BindWhenPresent()
    {
        var config = JsonSerializer.Deserialize<MainConfig>(
            """
            {
              "BioTemplates": { "Playing": "{source_icon} {artist} - {title}", "Paused": "⏸ {title}", "Idle": "Idle" },
              "RestoreBio": { "Enabled": true, "AfterIdleSeconds": 600, "OnPause": false, "OnShutdown": true },
              "PublishDelaySeconds": 15
            }
            """)!;

        Assert.NotNull(config.BioTemplates);
        Assert.Equal("{source_icon} {artist} - {title}", config.BioTemplates!.Playing);
        Assert.Equal("⏸ {title}", config.BioTemplates.Paused);
        Assert.Equal("Idle", config.BioTemplates.Idle);

        Assert.NotNull(config.RestoreBio);
        Assert.True(config.RestoreBio!.Enabled);
        Assert.Equal(600, config.RestoreBio.AfterIdleSeconds);
        Assert.False(config.RestoreBio.OnPause);
        Assert.True(config.RestoreBio.OnShutdown);

        Assert.Equal(15, config.PublishDelaySeconds);
    }

    [Fact]
    public void MainConfig_RestoreBio_DefaultsAreSensibleWhenSectionPresentButPartial()
    {
        var config = JsonSerializer.Deserialize<MainConfig>("""{"RestoreBio":{"Enabled":true}}""")!;

        Assert.True(config.RestoreBio!.Enabled);
        Assert.Equal(300, config.RestoreBio.AfterIdleSeconds);
        Assert.True(config.RestoreBio.OnPause);
        Assert.True(config.RestoreBio.OnShutdown);
    }

    [Fact]
    public void Validate_OldConfigWithoutNewSections_HasNoErrors()
    {
        var oldConfig = TestConfig.Basic();

        var result = MainConfigValidation.Validate(oldConfig);

        Assert.Empty(result.Errors);
        Assert.Equal(0, oldConfig.PublishDelaySeconds);
        Assert.Null(oldConfig.BioTemplates);
        Assert.Null(oldConfig.RestoreBio);
    }

    [Fact]
    public void Validate_MissingRequiredSections_ReportsCriticalErrors()
    {
        var result = MainConfigValidation.Validate(TestConfig.FromJson("{}"));

        Assert.Contains(result.Errors, e => e.Contains("TelegramAccount"));
        Assert.Contains(result.Errors, e => e.Contains("Settings"));
    }

    [Fact]
    public void Validate_OutOfRangeIntervals_AreWarningsNotErrors()
    {
        var config = TestConfig.FromJson("""
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": true, "Interval": 5, "WaitInterval": 5000 }
            }
            """);

        var result = MainConfigValidation.Validate(config);

        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("Interval=5"));
        Assert.Contains(result.Warnings, w => w.Contains("WaitInterval=5000"));
    }

    [Fact]
    public void Validate_BotTokenWithoutOwner_IsWarningNotError()
    {
        var config = TestConfig.Basic(""" "Bot": { "Token": "123:abc" } """);

        var result = MainConfigValidation.Validate(config);

        // Missing owner must not stop the application — only disable the commands.
        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("OwnerUserId"));
    }

    [Fact]
    public void Validate_InvalidOwnerUserId_IsWarningNotError()
    {
        var config = TestConfig.Basic(""" "Bot": { "Token": "123:abc", "OwnerUserId": -5 } """);

        var result = MainConfigValidation.Validate(config);

        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("OwnerUserId"));
    }

    [Fact]
    public void Validate_NegativePublishDelay_IsWarning()
    {
        var config = TestConfig.FromJson("""
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": true, "Interval": 30, "WaitInterval": 90 },
              "PublishDelaySeconds": -3
            }
            """);

        var result = MainConfigValidation.Validate(config);

        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("PublishDelaySeconds"));
    }

    [Theory]
    [InlineData("known {artist} known {title}", 0)]
    [InlineData("known {artist} unknown {bogus} known", 1)]
    [InlineData("{artist}{title}{album}{source}{source_icon}{duration}{original_bio}{indicator}", 0)]
    [InlineData("{empty} {artist}", 1)]
    public void FindUnknownVariables_DetectsOnlyUnknownPlaceholders(string template, int expectedUnknown)
    {
        var unknown = MainConfigValidation.FindUnknownVariables(template);
        Assert.Equal(expectedUnknown, unknown.Count);
    }
}
