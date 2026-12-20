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
    BotSettings? Bot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BioTemplates? BioTemplates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RestoreBioSettings? RestoreBio = null,
    int PublishDelaySeconds = 0,
    bool AllowNonAtomicConfigWrites = false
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

/// <summary>Optional Telegram bot for management commands and notifications.</summary>
public record BotSettings
{
    /// <summary>Bot token from BotFather. Empty token disables the bot entirely.</summary>
    public string Token { get; set; } = "";

    /// <summary>
    ///     Explicit owner binding: the Telegram user id (numbers only, from @userinfobot)
    ///     allowed to use management commands. When it is missing or invalid, management
    ///     commands are disabled while the rest of the application keeps working.
    /// </summary>
    public long? OwnerUserId { get; set; }

    /// <summary>Send state-change notifications to the owner. Default: true.</summary>
    public bool NotifyOnStateChange { get; set; } = true;

    /// <summary>
    ///     Legacy owner binding: private chat id from the first <c>/start</c>; kept for
    ///     backward compatibility with configs written before <see cref="OwnerUserId" />.
    /// </summary>
    public long? ChatId { get; set; }

    /// <summary>
    ///     Default language of the bot's messages: "en" (default) or "ru". The owner can
    ///     switch it at runtime with /lang, which also saves it here.
    /// </summary>
    public string? Language { get; set; }
}

/// <summary>
///     Optional bio templates per playback state. Missing/absent fields keep the legacy
///     <c>{indicator} {artist} - {title}</c> behaviour.
/// </summary>
public record BioTemplates
{
    /// <summary>Template used while a track is playing. Null → legacy format.</summary>
    public string? Playing { get; set; }

    /// <summary>Template used while a provider reports a paused track. Null → legacy pause behaviour.</summary>
    public string? Paused { get; set; }

    /// <summary>Template used after the idle window passes. Null → legacy behaviour.</summary>
    public string? Idle { get; set; }
}

/// <summary>Optional restoration of the user's original bio. Disabled by default.</summary>
public record RestoreBioSettings
{
    public bool Enabled { get; set; }

    /// <summary>Idle seconds after which the original bio is restored. Default: 300.</summary>
    public int AfterIdleSeconds { get; set; } = 300;

    /// <summary>Restore when /pause is used. Default: true.</summary>
    public bool OnPause { get; set; } = true;

    /// <summary>Restore on clean shutdown. Default: true.</summary>
    public bool OnShutdown { get; set; } = true;
}
