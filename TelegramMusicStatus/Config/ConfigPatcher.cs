using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramMusicStatus.Config;

/// <summary>
///     Patches config.json in place without re-serializing the strongly-typed model,
///     so keys added by other tools (or future versions) are never dropped.
/// </summary>
public static class ConfigPatcher
{
    private static readonly object Sync = new();

    public static void Patch(Action<JsonObject> mutate)
    {
        var path = Config<MainConfig>.FilePath;
        lock (Sync)
        {
            JsonObject config;
            if (File.Exists(path))
            {
                var fileData = File.ReadAllText(path);
                config = string.IsNullOrWhiteSpace(fileData)
                    ? new JsonObject()
                    : JsonNode.Parse(fileData) as JsonObject ?? new JsonObject();
            }
            else
            {
                config = new JsonObject();
            }

            mutate(config);
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(path, config.ToJsonString(jsonOptions));
        }
    }

    /// <summary>Sets a top-level key to the given JSON value.</summary>
    public static void SetTopLevel(string key, JsonNode? value)
    {
        Patch(config => config[key] = value);
    }
}
