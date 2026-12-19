using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

public class BotCommandParserTests
{
    [Theory]
    [InlineData("/status", "/status", "")]
    [InlineData("/pause", "/pause", "")]
    [InlineData("/setbio Hello world", "/setbio", "Hello world")]
    [InlineData("/interval 45", "/interval", "45")]
    [InlineData("/HELP", "/help", "")]
    [InlineData("/setbio@MyBot   spaced args  ", "/setbio", "spaced args  ")]
    public void TryParse_ValidCommands_Succeeds(string text, string expectedCommand, string expectedArgs)
    {
        Assert.True(BotCommandParser.TryParse(text, "MyBot", out var command, out var args));
        Assert.Equal(expectedCommand, command);
        Assert.Equal(expectedArgs, args);
    }

    [Fact]
    public void TryParse_TargetedAtOtherBot_IsRejected()
    {
        Assert.False(BotCommandParser.TryParse("/status@OtherBot", "MyBot", out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("just a message")]
    [InlineData("/")]
    public void TryParse_NonCommands_Fail(string? text)
    {
        Assert.False(BotCommandParser.TryParse(text, "MyBot", out _, out _));
    }

    [Fact]
    public void TryParse_TargetedCommand_MatchesUsernameCaseInsensitively()
    {
        Assert.True(BotCommandParser.TryParse("/start@mybot", "MyBot", out var command, out _));
        Assert.Equal("/start", command);
    }
}
