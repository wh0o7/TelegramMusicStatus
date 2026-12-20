using System.Text;
using System.Text.RegularExpressions;
using TelegramMusicStatus.Config;

namespace TelegramMusicStatus.Services;

/// <summary>
///     Recognises a bio this app wrote itself (a leftover status after a crash or kill), so it
///     is never saved as a user default bio or captured as the user's "original". Covers the
///     legacy <c>{indicator} {artist} - {title}</c> line (also without an artist or cut at the
///     70-char limit) and every configured <c>BioTemplates</c> state. A template is only
///     recognisable through its fixed parts — literal text, the indicator, the source icon or
///     source name; a template made of track values alone (<c>{artist} - {title}</c>) cannot be
///     told apart from a hand-written bio and is not matched.
/// </summary>
public static class AppStatusDetector
{
    private const string Ellipsis = "...";

    private static readonly Regex Placeholder = new(@"\{([^{}]*)\}", RegexOptions.Compiled);

    /// <summary>Characters that the formatter may drop together with an empty value.</summary>
    private static readonly char[] Separators = ['—', '–', '-', '(', ')', '[', ']'];

    private static readonly string[] SourceNames = ["Spotify", "LastFm", "YandexMusic"];
    private static readonly string[] SourceIcons = ["🎧", "📻", "🎵"];

    public static bool LooksLikeAppStatus(string? bio, MainConfig? config)
    {
        if (string.IsNullOrWhiteSpace(bio)) return false;

        var indicator = config?.PlayingIndicator ?? Utils.DefaultPlayingIndicator;
        if (IsLegacyStatus(bio, indicator)) return true;

        var templates = config?.BioTemplates;
        if (templates is null) return false;
        return new[] { templates.Playing, templates.Paused, templates.Idle }
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Any(t => MatchesTemplate(bio, t!, indicator));
    }

    /// <summary>
    ///     Legacy line: the indicator, a space and a track name. With an empty indicator only
    ///     the historic strict shape is trusted (anything else would match ordinary bios).
    /// </summary>
    internal static bool IsLegacyStatus(string bio, string indicator)
    {
        if (string.IsNullOrWhiteSpace(indicator)) return Utils.IsValidTrackInfoFormat(bio, indicator);
        return bio.StartsWith(indicator + " ", StringComparison.Ordinal) &&
               bio.Length > indicator.Length + 1 &&
               !string.IsNullOrWhiteSpace(bio[(indicator.Length + 1)..]);
    }

    internal static bool MatchesTemplate(string bio, string template, string indicator)
    {
        var tokens = Tokenize(template, indicator);
        var firstDistinct = tokens.FindIndex(t => t.Distinct);
        if (firstDistinct < 0) return false; // nothing fixed to recognise it by

        var full = new StringBuilder("^");
        foreach (var token in tokens) full.Append(token.Pattern);
        full.Append('$');
        if (Regex.IsMatch(bio, full.ToString(), RegexOptions.Singleline)) return true;

        // Cut at the bio limit ("…..."): the visible part must still start like the template
        // up to (and including) its first fixed part.
        // (Grapheme-safe cutting may stop a few chars short of the limit.)
        if (bio.Length >= BioFormatter.MaxBioLength - 10 &&
            bio.EndsWith(Ellipsis, StringComparison.Ordinal))
        {
            var visible = bio[..^Ellipsis.Length];
            var prefix = new StringBuilder("^");
            for (var i = 0; i <= firstDistinct; i++) prefix.Append(tokens[i].Pattern);
            return Regex.IsMatch(visible, prefix.ToString(), RegexOptions.Singleline);
        }

        return false;
    }

    private static List<Token> Tokenize(string template, string indicator)
    {
        var tokens = new List<Token>();
        var position = 0;
        foreach (Match match in Placeholder.Matches(template))
        {
            AddLiteral(tokens, template[position..match.Index]);
            tokens.Add(PlaceholderToken(match.Groups[1].Value, indicator));
            position = match.Index + match.Length;
        }

        AddLiteral(tokens, template[position..]);
        return tokens;
    }

    private static Token PlaceholderToken(string name, string indicator)
    {
        return name switch
        {
            "indicator" when !string.IsNullOrWhiteSpace(indicator) => new Token(Regex.Escape(indicator), true),
            "source_icon" => new Token("(?:" + string.Join('|', SourceIcons.Select(Regex.Escape)) + ")", true),
            "source" => new Token("(?:" + string.Join('|', SourceNames.Select(Regex.Escape)) + ")?", false),
            "artist" or "title" or "album" or "duration" or "original_bio" or "indicator" => Wildcard,
            // Unknown placeholders are published literally by the formatter.
            _ => new Token(Regex.Escape("{" + name + "}"), true)
        };
    }

    private static void AddLiteral(List<Token> tokens, string literal)
    {
        if (literal.Length == 0) return;
        // Text made of separators/brackets/spaces only may vanish with an empty value.
        if (literal.All(c => char.IsWhiteSpace(c) || Separators.Contains(c)))
        {
            tokens.Add(Wildcard);
            return;
        }

        // Whitespace collapses and trims in the formatter: match any run (or none).
        var parts = Regex.Split(literal.Trim(), @"\s+").Select(Regex.Escape);
        tokens.Add(new Token(@"\s*" + string.Join(@"\s*", parts) + @"\s*", true));
    }

    private static readonly Token Wildcard = new(".*?", false);

    private sealed record Token(string Pattern, bool Distinct);
}
