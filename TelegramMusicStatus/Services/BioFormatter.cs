using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

/// <summary>Context values available to bio templates that do not come from the track itself.</summary>
public sealed record BioContext(string? Source, string Indicator, string? OriginalBio);

/// <summary>
///     Testable bio formatting: builds the final bio from an optional per-state template and
///     structured <see cref="TrackInfo" /> metadata. Substitution is a single pass over the
///     template — substituted values are never re-interpreted, so a track title containing
///     <c>{artist}</c> stays literal. Unknown placeholders are left as-is (validation warns
///     about them up front). Length handling is grapheme/surrogate safe within the current
///     70-character limit.
/// </summary>
public static class BioFormatter
{
    /// <summary>The bio length limit used by the current implementation (chars).</summary>
    public const int MaxBioLength = 70;

    private static readonly Regex PlaceholderPattern = new(@"\{([^{}]*)\}", RegexOptions.Compiled);

    /// <summary>
    ///     Formats the bio for one playback state. A null or empty template keeps the legacy
    ///     <c>{indicator} {artist} - {title}</c> behaviour.
    /// </summary>
    public static string Format(string? template, TrackInfo? track, BioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(template))
        {
            // Legacy format: {indicator} {artist} - {title} — single implementation in Utils
            // so template-less behaviour stays byte-identical to the pre-template version.
            // Note the parameter order: FormatTrackInfo(input, indicator).
            return Utils.FormatTrackInfo(track?.FallbackTitle ?? "", context.Indicator);
        }

        var values = BuildValues(track, context);
        var resolved = Substitute(template, values);
        return ApplyLengthLimit(resolved);
    }

    /// <summary>
    ///     Applies the 70-char limit: grapheme-safe truncation with an ellipsis that fits
    ///     inside the limit (never splits a surrogate pair or a multi-char cluster).
    /// </summary>
    public static string ApplyLengthLimit(string text)
    {
        // Measured in UTF-16 units — the same unit as the truncation budget and the legacy
        // formatter — so a text of ≤70 graphemes but >70 units (emoji, flags) is still cut.
        if (text.Length <= MaxBioLength)
            return text;
        return TruncateToCharBudget(text, MaxBioLength - 3) + "...";
    }

    /// <summary>
    ///     Truncates to a UTF-16 char budget on text-element (grapheme) boundaries: the result
    ///     never ends inside a surrogate pair or splits a combining sequence.
    /// </summary>
    public static string TruncateToCharBudget(string text, int charBudget)
    {
        if (charBudget <= 0)
            return "";
        if (text.Length <= charBudget)
            return text;

        var builder = new StringBuilder(charBudget);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            if (builder.Length + element.Length > charBudget)
                break;
            builder.Append(element);
        }

        return builder.ToString();
    }

    /// <summary>Number of text elements (user-perceived characters) in <paramref name="text" />.</summary>
    public static int TextElementLength(string text)
    {
        var count = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            count++;
        return count;
    }

    /// <summary>Formats a duration as m:ss (or h:mm:ss when an hour or longer).</summary>
    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is null || duration.Value <= TimeSpan.Zero)
            return "";
        var value = duration.Value;
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:D2}:{value.Seconds:D2}"
            : $"{value.Minutes}:{value.Seconds:D2}";
    }

    private static Dictionary<string, string> BuildValues(TrackInfo? track, BioContext context)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["artist"] = track?.Artist ?? "",
            ["title"] = track?.Title ?? "",
            ["album"] = track?.Album ?? "",
            ["source"] = context.Source ?? "",
            ["source_icon"] = SourceIcon(context.Source),
            ["duration"] = FormatDuration(track?.Duration),
            ["original_bio"] = context.OriginalBio ?? "",
            ["indicator"] = context.Indicator
        };
    }

    private static string Substitute(string template, Dictionary<string, string> values)
    {
        var result = template;

        // Pass 1: drop placeholders whose value is empty, together with one adjacent
        // template separator, so "{artist} - {title}" with no artist does not leave " - ".
        foreach (var (name, value) in values)
        {
            if (value.Length != 0)
                continue;
            var pattern = @"(\s*[—–-]\s*)?\{" + Regex.Escape(name) + @"\}(\s*[—–-]\s*)?";
            // Between two neighbours ("{artist} - {album} - {title}") keep one separator;
            // at an edge drop the dangling one.
            result = Regex.Replace(result, pattern,
                m => m.Groups[1].Success && m.Groups[2].Success ? m.Groups[2].Value : "");
        }

        // Tidy up the template only (before values are inserted, so brackets inside a real
        // title stay intact): drop bracket pairs left empty by removed values ("({album})").
        result = Regex.Replace(result, @"[\(\[]\s*[\)\]]", "");

        // Pass 2 (single): substitute remaining placeholders. Values are never re-scanned,
        // so a title that itself contains "{...}" stays literal.
        result = PlaceholderPattern.Replace(result, match =>
        {
            var name = match.Groups[1].Value;
            return values.TryGetValue(name, out var value) ? value : match.Value;
        });

        // Collapse the doubles left behind and trim.
        result = Regex.Replace(result, @"\s{2,}", " ");
        return result.Trim();
    }

    private static string SourceIcon(string? source)
    {
        return source switch
        {
            not null when source.Contains("Spotify", StringComparison.OrdinalIgnoreCase) => "🎧",
            not null when source.Contains("LastFm", StringComparison.OrdinalIgnoreCase) => "📻",
            not null when source.Contains("Yandex", StringComparison.OrdinalIgnoreCase) => "🎵",
            _ => "🎵"
        };
    }
}
