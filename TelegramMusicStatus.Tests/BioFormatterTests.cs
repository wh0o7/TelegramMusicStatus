using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     BioFormatter: template substitution, unknown placeholders, empty values,
///     grapheme/surrogate-safe truncation and legacy-format equivalence.
/// </summary>
public class BioFormatterTests
{
    private static readonly BioContext Context = new("Spotify", "Now Playing:", "My original bio");

    private static TrackInfo Track(
        string? artist = "Artist", string? title = "Title", string? album = "Album",
        TimeSpan? duration = null, string? id = "t1")
    {
        return new TrackInfo(title, artist, album, duration, id);
    }

    [Fact]
    public void Format_KnownVariables_AreSubstituted()
    {
        var track = Track(duration: TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(5));

        var result = BioFormatter.Format(
            "{source_icon} {artist} — {title} ({album}, {duration}) [{source}]",
            track, Context);

        Assert.Equal("🎧 Artist — Title (Album, 4:05) [Spotify]", result);
    }

    [Fact]
    public void Format_UnknownPlaceholder_IsLeftAsIs_AndValidationWarns()
    {
        var result = BioFormatter.Format("{artist} {bogus}", Track(), Context);

        Assert.Equal("Artist {bogus}", result);

        var unknown = TelegramMusicStatus.Config.MainConfigValidation.FindUnknownVariables("{artist} {bogus}");
        Assert.Contains("bogus", unknown);
        Assert.DoesNotContain("artist", unknown);
    }

    [Fact]
    public void Format_SubstitutedValues_AreNotReinterpreted()
    {
        // A track title that itself contains a placeholder must stay literal.
        var track = Track(title: "Song {artist} Remix");

        var result = BioFormatter.Format("{title} by {artist}", track, Context);

        Assert.Equal("Song {artist} Remix by Artist", result);
    }

    [Fact]
    public void Format_EmptyValues_LeaveNoDanglingSeparatorsOrNullText()
    {
        var noAlbum = new TrackInfo("Title", "Artist", Album: null);

        var result = BioFormatter.Format("{artist} - {title} ({album})", noAlbum, Context);

        Assert.Equal("Artist - Title", result);
        Assert.DoesNotContain("null", result);
        Assert.DoesNotContain("()", result);
        Assert.DoesNotContain("  ", result);
    }

    [Fact]
    public void Format_AllValuesEmpty_ProducesEmptyOrWhitespaceOnly()
    {
        var empty = new TrackInfo(null, null, null, null, null);
        var context = new BioContext(null, "", null);

        var result = BioFormatter.Format("{artist} - {title} {album} {duration}", empty, context);

        Assert.Equal("", result.Trim());
        Assert.DoesNotContain("null", result);
    }

    [Fact]
    public void Format_DurationFormatting_IsMsSs_AndHoursWhenLong()
    {
        Assert.Equal("4:05", BioFormatter.FormatDuration(TimeSpan.FromSeconds(245)));
        Assert.Equal("1:02:03", BioFormatter.FormatDuration(TimeSpan.FromSeconds(3723)));
        Assert.Equal("", BioFormatter.FormatDuration(null));
        Assert.Equal("", BioFormatter.FormatDuration(TimeSpan.Zero));
    }

    [Fact]
    public void Format_SourceIcon_MatchesProvider()
    {
        Assert.Equal("🎧", BioFormatter.Format("{source_icon}", Track(),
            new BioContext("Spotify", "", "")));
        Assert.Equal("📻", BioFormatter.Format("{source_icon}", Track(),
            new BioContext("LastFm", "", "")));
        Assert.Equal("🎵", BioFormatter.Format("{source_icon}", Track(),
            new BioContext("YandexMusic", "", "")));
    }

    [Fact]
    public void Format_OriginalBioVariable_UsesCapturedValue()
    {
        var result = BioFormatter.Format("{original_bio}", Track(), Context);
        Assert.Equal("My original bio", result);

        var noCapture = BioFormatter.Format("{original_bio}", Track(),
            new BioContext("Spotify", "Now Playing:", null));
        Assert.Equal("", noCapture);
    }

    [Fact]
    public void Format_NullTemplate_FallsBackToLegacyFormat()
    {
        var track = Track();
        var legacy = Utils.FormatTrackInfo(track.FallbackTitle, "Now Playing:");

        Assert.Equal(legacy, BioFormatter.Format(null, track, Context));
        Assert.Equal(legacy, BioFormatter.Format("   ", track, Context));
    }

    [Fact]
    public void ApplyLengthLimit_SplitsOnEmojiBoundaries_NeverInsideSurrogatePairs()
    {
        // Each emoji is one text element but two UTF-16 units — 100 of them exceed 70 chars.
        var input = string.Concat(Enumerable.Repeat("🎶", 100));

        var result = BioFormatter.ApplyLengthLimit(input);

        Assert.True(result.Length <= 70, $"Length is {result.Length}");
        Assert.EndsWith("...", result);
        for (var i = 0; i < result.Length; i++)
        {
            if (char.IsHighSurrogate(result[i]))
            {
                Assert.True(i + 1 < result.Length && char.IsLowSurrogate(result[i + 1]),
                    "Lone high surrogate produced by truncation");
            }
        }
    }

    [Fact]
    public void ApplyLengthLimit_SplitsOnGraphemeClusters_NotCodePoints()
    {
        // "e" + combining acute (decomposed): one user-perceived character, two UTF-16 units.
        var cluster = "e\u0301"; // decomposed: base + combining acute
        var input = string.Concat(Enumerable.Repeat(cluster, 80)); // 160 UTF-16 units, 80 clusters

        var result = BioFormatter.ApplyLengthLimit(input);

        Assert.True(result.Length <= 70, $"Length is {result.Length}");
        Assert.EndsWith("...", result);
        // The cut must not strand a combining mark without its base.
        Assert.DoesNotContain("\u0301...", result);
        Assert.Equal(33 * 2 + 3, result.Length); // 33 whole clusters + "..."
    }

    [Fact]
    public void ApplyLengthLimit_ShortTextUntouched()
    {
        Assert.Equal("short bio", BioFormatter.ApplyLengthLimit("short bio"));
        Assert.Equal(70, BioFormatter.ApplyLengthLimit(new string('x', 70)).Length);
    }

    [Fact]
    public void TruncateToCharBudget_NeverExceedsBudget()
    {
        var budget = 10;
        var result = BioFormatter.TruncateToCharBudget("曲がり道は曲がり道", budget);
        Assert.True(result.Length <= budget);
    }

    [Fact]
    public void Format_LongTemplateResult_IsCappedAt70WithEllipsis()
    {
        var track = Track(new string('A', 200), new string('B', 200), new string('C', 200));

        var result = BioFormatter.Format("{artist} - {title} ({album})", track, Context);

        Assert.True(result.Length <= 70, $"Length is {result.Length}");
        Assert.EndsWith("...", result);
    }

    [Fact]
    public void ApplyLengthLimit_FlagEmoji_IsOneGrapheme_NotSplit()
    {
        // 🇪🇪 is two regional indicators: one text element, four UTF-16 units.
        var flag = "\U0001F1EA\U0001F1EA";
        var text = flag + new string('x', 70); // 1 element + 70 chars > 70 limit

        var result = BioFormatter.ApplyLengthLimit(text);

        Assert.StartsWith(flag, result); // the whole cluster stays intact at the cut point
        Assert.EndsWith("...", result);
        Assert.True(BioFormatter.TextElementLength(result) <= 70);
    }

    [Fact]
    public void ApplyLengthLimit_FamilyEmoji_IsOneGrapheme_NotSplit()
    {
        var family = "\U0001F468‍\U0001F469‍\U0001F467‍\U0001F466"; // 👨‍👩‍👧‍👦
        var text = family + new string('x', 70);

        var result = BioFormatter.ApplyLengthLimit(text);

        Assert.StartsWith(family, result); // the whole cluster stays intact
        Assert.True(BioFormatter.TextElementLength(result) <= 70);
    }

    [Fact]
    public void ApplyLengthLimit_UnderLimit_MixedCyrillicAndEmojiUntouched()
    {
        var text = "Привет, мир! 🎵曲がり道";

        Assert.Equal(text, BioFormatter.ApplyLengthLimit(text));
    }

    [Fact]
    public void Format_EmojiInTitle_PreservedAsWholeClusters()
    {
        var track = Track("Артист", "Трек \U0001F3B5", null);
        var context = new BioContext("Spotify", "🎵", null);

        var result = BioFormatter.Format("{artist} - {title}", track, context);

        Assert.Contains("Артист", result);
        Assert.Contains("\U0001F3B5", result); // not a lone surrogate half
        Assert.DoesNotContain("�", result);
    }
}
