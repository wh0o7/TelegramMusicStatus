using System.Text.Json.Serialization;
using SpotifyAPI.Web;

namespace TelegramMusicStatus.Config;

public record MainConfig(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SpotifyApp SpotifyApp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Spotify? SpotifyAccount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Telegram TelegramAccount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Settings Settings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    LastFm? LastFmApi,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string?[]? UserBio,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? PlayingIndicator,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    YandexMusic? YandexMusicAccount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BotSettings? Bot = null
);

public record Telegram(
    string ApiId,
    string ApiHash,
    string PhoneNumber,
    string? MfaPassword,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? MTProxyUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TelegramSocks5Proxy? Socks5 = null);

public record TelegramSocks5Proxy(string Host, int Port, string? User, string? Password);
public record Spotify(string BearerToken, AuthorizationCodeTokenResponse? Response);
public record SpotifyApp(string ClientId, string ClientSecret);
public record Settings(bool IsDeployed, bool IsDefaultBioOnPause, int Interval, int WaitInterval);
public record LastFm(string ApiKey, string Username);
public record YandexMusic(string Token);

/// <summary>
///     Optional control-bot settings. Without <see cref="Token" /> the bot stays disabled.
///     The bot talks to Telegram over the Bot API (direct HTTPS), independent of the
///     MTProto user session; MTProxy/Socks5 in <c>TelegramAccount</c> do not apply to it.
/// </summary>
public record BotSettings(
    string Token,
    long? ChatId = null,
    bool NotifyOnStateChange = true);
