using System.Text.Json;
using System.Text.Json.Nodes;
using SharedConfig;

namespace TelegramMusicStatus.Config;

/// <summary>
///     Outcome of a config reload attempt. <c>Applied</c> is only <c>true</c> when a single
///     fresh snapshot was read, deserialized, validated and published atomically to the
///     live config — otherwise the previous settings remain untouched.
/// </summary>
internal sealed record ReloadOutcome(bool Applied, MainConfig? Entries,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

/// <summary>
///     The /reload pipeline as one pure, testable decision: read → deserialize → validate →
///     publish one immutable snapshot. No interval math, no bot reply formatting, no side
///     effects beyond the single <c>Publish</c> — so tests can prove that an invalid file
///     never reaches the live configuration and that exactly one snapshot is published.
/// </summary>
internal static class ConfigReloadPipeline
{
    public static async Task<ReloadOutcome> ApplyAsync(ConfigStore store, IConfig<MainConfig> target)
    {
        try
        {
            var doc = await store.ReadAsync();
            var fresh = doc.Deserialize<MainConfig>();
            if (fresh is null)
                return new ReloadOutcome(false, null, ["config.json is empty or is not a JSON object."], []);

            var validation = MainConfigValidation.Validate(fresh);
            if (validation.Errors.Count > 0)
                return new ReloadOutcome(false, null, validation.Errors, validation.Warnings);

            target.Publish(fresh);
            return new ReloadOutcome(true, fresh, [], validation.Warnings);
        }
        catch (Exception ex)
        {
            return new ReloadOutcome(false, null, [ex.Message], []);
        }
    }
}
