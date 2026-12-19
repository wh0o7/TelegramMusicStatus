using System.Text.Json;
using System.Text.Json.Nodes;
using TelegramMusicStatus.Config;
using Xunit;

namespace TelegramMusicStatus.Tests;

public class ConfigPatcherTests : IDisposable
{
    private readonly string _directory;

    public ConfigPatcherTests()
    {
        this._directory = Path.Combine(Path.GetTempPath(), "tms-patcher-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
        Config<MainConfig>.FilePath = Path.Combine(this._directory, "config.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this._directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp directory.
        }
    }

    [Fact]
    public void Patch_UpdatesTargetKey_AndPreservesEverythingElse()
    {
        File.WriteAllText(Config<MainConfig>.FilePath, """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1", "MfaPassword": "pw" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 30, "WaitInterval": 90 },
              "LastFmApi": { "ApiKey": "k", "Username": "u" },
              "PlayingIndicator": "🎵 ",
              "FutureSection": { "SomeNewKey": 42 }
            }
            """);

        ConfigPatcher.Patch(config =>
        {
            if (config["Settings"] is not JsonObject settings)
            {
                settings = new JsonObject();
                config["Settings"] = settings;
            }

            settings["Interval"] = 60;
        });

        var saved = JsonNode.Parse(File.ReadAllText(Config<MainConfig>.FilePath))!.AsObject();
        Assert.Equal(60, saved["Settings"]!["Interval"]!.GetValue<int>());
        Assert.Equal("pw", saved["TelegramAccount"]!["MfaPassword"]!.GetValue<string>());
        Assert.Equal("k", saved["LastFmApi"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("🎵 ", saved["PlayingIndicator"]!.GetValue<string>());
        // Keys the typed model does not even know about must survive.
        Assert.Equal(42, saved["FutureSection"]!["SomeNewKey"]!.GetValue<int>());
    }

    [Fact]
    public void Patch_CreatesMissingTopLevelAndNestedObjects()
    {
        ConfigPatcher.SetTopLevel("Bot", new JsonObject { ["ChatId"] = 12345L });

        var saved = JsonNode.Parse(File.ReadAllText(Config<MainConfig>.FilePath))!.AsObject();
        Assert.Equal(12345, saved["Bot"]!["ChatId"]!.GetValue<long>());
    }

    [Fact]
    public void MainConfig_DeserializesBotSection_AndDefaultsWhenAbsent()
    {
        var withBot = JsonSerializer.Deserialize<MainConfig>("""{"Bot":{"Token":"123:abc","ChatId":777,"NotifyOnStateChange":false}}""")!;
        Assert.NotNull(withBot.Bot);
        Assert.Equal("123:abc", withBot.Bot!.Token);
        Assert.Equal(777, withBot.Bot.ChatId);
        Assert.False(withBot.Bot.NotifyOnStateChange);

        var withoutBot = JsonSerializer.Deserialize<MainConfig>("""{"Settings":{"IsDeployed":true,"IsDefaultBioOnPause":true,"Interval":30,"WaitInterval":90}}""")!;
        Assert.Null(withoutBot.Bot);

        var tokenOnly = JsonSerializer.Deserialize<MainConfig>("""{"Bot":{"Token":"123:abc"}}""")!;
        Assert.NotNull(tokenOnly.Bot);
        Assert.Null(tokenOnly.Bot!.ChatId);
        Assert.True(tokenOnly.Bot.NotifyOnStateChange);
    }
}
