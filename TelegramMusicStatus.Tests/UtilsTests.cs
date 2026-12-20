using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

public class UtilsTests
{
    [Fact]
    public void FormatTrackInfo_DefaultIndicator_PrefixesStatus()
    {
        var result = Utils.FormatTrackInfo("Song - Artist");
        Assert.Equal("Now Playing: Song - Artist", result);
    }

    [Fact]
    public void FormatTrackInfo_DefaultIndicator_KeepsStatusWithin70Chars()
    {
        // The old implementation measured the input against the default prefix
        // length (70 - 12 = 58) and could return an untruncated 71-char status.
        var input = new string('a', 58);
        var result = Utils.FormatTrackInfo(input);
        Assert.True(result.Length <= 70, $"Length is {result.Length}");
    }

    [Fact]
    public void FormatTrackInfo_InputExactlyAtLimit_IsNotTruncated()
    {
        // "Now Playing:" (12) + space + 57 chars = exactly 70.
        var input = new string('a', 57);
        var result = Utils.FormatTrackInfo(input);
        Assert.Equal($"Now Playing: {input}", result);
        Assert.Equal(70, result.Length);
    }

    [Fact]
    public void FormatTrackInfo_LongCustomIndicator_StillCappedAt70Chars()
    {
        // The old implementation used the *default* prefix length when deciding
        // whether to truncate, so a long custom indicator produced >70 chars.
        var indicator = new string('i', 20);
        var input = new string('a', 55);
        var result = Utils.FormatTrackInfo(input, indicator);
        Assert.True(result.Length <= 70, $"Length is {result.Length}");
        Assert.EndsWith("...", result);
    }

    [Theory]
    [InlineData("Now Playing: Song - Artist", true)]
    [InlineData("Song - Artist", false)]
    [InlineData("Now Playing: Song. Something - The Band", true)]
    [InlineData("Now Playing: ", false)]
    [InlineData("", false)]
    public void IsValidTrackInfoFormat_DefaultIndicator(string input, bool expected)
    {
        Assert.Equal(expected, Utils.IsValidTrackInfoFormat(input));
    }

    [Fact]
    public void IsValidTrackInfoFormat_IndicatorWithRegexMetacharacters_DoesNotThrow()
    {
        var indicator = "(feat. *) [beta] +";

        // The old implementation inlined the indicator into the pattern without
        // Regex.Escape, which threw on indicators like this one.
        Assert.True(Utils.IsValidTrackInfoFormat($"{indicator} Song - Artist", indicator));
        Assert.False(Utils.IsValidTrackInfoFormat("Now Playing: Song - Artist", indicator));
    }

    [Fact]
    public void IsValidTrackInfoFormat_DotsInTrackTitle_AreAccepted()
    {
        // The old implementation stripped every '.' before matching, which made
        // dotted titles match incorrectly in edge cases.
        Assert.True(Utils.IsValidTrackInfoFormat("Now Playing: Mr. Brightside - The Killers"));
    }
}
