using System.Text.Json.Nodes;
using SpotifyAPI.Web;
using SpotifyBearerTokenGetter.Config;
using Xunit;

namespace TelegramMusicStatus.Tests;

public class ConfigStoreTests : IDisposable
{
    private readonly string _directory;

    public ConfigStoreTests()
    {
        this._directory = Path.Combine(Path.GetTempPath(), "tms-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._directory);
        ConfigStore.FilePath = Path.Combine(this._directory, "config.json");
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
    public void WriteSpotifyTokens_PreservesUnrelatedConfigSections()
    {
        File.WriteAllText(ConfigStore.FilePath, """
            {
              "TelegramAccount": {
                "ApiId": "12345",
                "ApiHash": "hash",
                "PhoneNumber": "+375000000000",
                "MfaPassword": "secret",
                "MTProxyUrl": "https://t.me/proxy?server=1.2.3.4&port=443&secret=abc",
                "Socks5": { "Host": "127.0.0.1", "Port": 1080, "User": null, "Password": null }
              },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": false, "Interval": 30, "WaitInterval": 90 },
              "LastFmApi": { "ApiKey": "lastfm-key", "Username": "user" },
              "YandexMusicAccount": { "Token": "yandex-token" },
              "PlayingIndicator": "🎵 ",
              "UserBio": ["Default bio"]
            }
            """);

        ConfigStore.WriteSpotifyTokens("client-id", "client-secret",
            new AuthorizationCodeTokenResponse { AccessToken = "access-token" });

        var saved = JsonNode.Parse(File.ReadAllText(ConfigStore.FilePath))!.AsObject();

        // Everything outside the Spotify section must survive untouched:
        // the old strongly-typed rewrite dropped these fields entirely.
        Assert.Equal("secret", saved["TelegramAccount"]!["MfaPassword"]!.GetValue<string>());
        Assert.Equal("https://t.me/proxy?server=1.2.3.4&port=443&secret=abc",
            saved["TelegramAccount"]!["MTProxyUrl"]!.GetValue<string>());
        Assert.Equal(1080, saved["TelegramAccount"]!["Socks5"]!["Port"]!.GetValue<int>());
        Assert.Equal(90, saved["Settings"]!["WaitInterval"]!.GetValue<int>());
        Assert.Equal("lastfm-key", saved["LastFmApi"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("yandex-token", saved["YandexMusicAccount"]!["Token"]!.GetValue<string>());
        Assert.Equal("🎵 ", saved["PlayingIndicator"]!.GetValue<string>());
        Assert.Equal("Default bio", saved["UserBio"]![0]!.GetValue<string>());

        // The Spotify section is written.
        Assert.Equal("access-token", saved["SpotifyAccount"]!["BearerToken"]!.GetValue<string>());
        Assert.NotNull(saved["SpotifyAccount"]!["Response"]);
        Assert.Equal("client-id", saved["SpotifyApp"]!["ClientId"]!.GetValue<string>());
        Assert.Equal("client-secret", saved["SpotifyApp"]!["ClientSecret"]!.GetValue<string>());
    }

    [Fact]
    public void WriteSpotifyTokens_OnMissingConfig_CreatesMinimalConfig()
    {
        Assert.False(File.Exists(ConfigStore.FilePath));

        ConfigStore.WriteSpotifyTokens("cid", "csec",
            new AuthorizationCodeTokenResponse { AccessToken = "tok" });

        var saved = JsonNode.Parse(File.ReadAllText(ConfigStore.FilePath))!.AsObject();
        Assert.Equal("tok", saved["SpotifyAccount"]!["BearerToken"]!.GetValue<string>());
        Assert.Equal("cid", saved["SpotifyApp"]!["ClientId"]!.GetValue<string>());
        Assert.Equal("csec", saved["SpotifyApp"]!["ClientSecret"]!.GetValue<string>());
    }

    [Fact]
    public void ReadSpotifyApp_ReturnsNull_WhenConfigMissing()
    {
        Assert.False(File.Exists(ConfigStore.FilePath));
        Assert.Null(ConfigStore.ReadSpotifyApp());
    }

    [Fact]
    public void ReadSpotifyApp_ReadsCredentialsFromExistingConfig()
    {
        File.WriteAllText(ConfigStore.FilePath, """
            {
              "SpotifyApp": { "ClientId": "id-1", "ClientSecret": "sec-1" },
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" }
            }
            """);

        var spotifyApp = ConfigStore.ReadSpotifyApp();

        Assert.NotNull(spotifyApp);
        Assert.Equal("id-1", spotifyApp.Value.ClientId);
        Assert.Equal("sec-1", spotifyApp.Value.ClientSecret);
    }
}
