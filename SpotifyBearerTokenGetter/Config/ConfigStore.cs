using System.Text.Json;
using System.Text.Json.Nodes;
using SpotifyAPI.Web;

namespace SpotifyBearerTokenGetter.Config;

/// <summary>
///     Minimal, schema-agnostic access to the shared config.json.
///     Only the Spotify-related keys are read or written, so every other
///     section (Telegram, LastFm, Yandex, proxies, settings, ...) is preserved
///     exactly as it was — the old strongly-typed config rewrite silently
///     dropped fields that were added after this helper was written.
/// </summary>
public static class ConfigStore
{
    public static string FilePath { get; set; } = "./config.json";

    public static (string? ClientId, string? ClientSecret)? ReadSpotifyApp()
    {
        if (!File.Exists(FilePath)) return null;

        var config = ParseConfig();
        if (config?["SpotifyApp"] is not JsonObject app) return null;
        return (GetString(app, "ClientId"), GetString(app, "ClientSecret"));
    }

    public static void WriteSpotifyTokens(string clientId, string clientSecret, AuthorizationCodeTokenResponse token)
    {
        var config = ParseConfig() ?? new JsonObject();

        config["SpotifyApp"] = new JsonObject
        {
            ["ClientId"] = clientId,
            ["ClientSecret"] = clientSecret
        };
        config["SpotifyAccount"] = new JsonObject
        {
            ["BearerToken"] = token.AccessToken,
            ["Response"] = JsonSerializer.SerializeToNode(token)
        };

        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(FilePath, config.ToJsonString(jsonOptions));
    }

    private static JsonObject? ParseConfig()
    {
        if (!File.Exists(FilePath)) return null;
        var fileData = File.ReadAllText(FilePath);
        if (string.IsNullOrWhiteSpace(fileData)) return null;
        return JsonNode.Parse(fileData) as JsonObject;
    }

    private static string? GetString(JsonObject obj, string key)
    {
        return obj[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;
    }
}
