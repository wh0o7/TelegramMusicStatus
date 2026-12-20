using Telegram.Bot.Types.Enums;
using TelegramMusicStatus.Config;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Bot authorization: the owner comes only from explicit OwnerUserId (legacy ChatId
///     fallback); no auto-bind exists, commands are private-chat-only and owner-only.
/// </summary>
public class BotAuthorizationTests
{
    [Fact]
    public void ResolveOwnerUserId_PrefersExplicitOwnerUserId()
    {
        var bot = new BotSettings { Token = "t", OwnerUserId = 111, ChatId = 222 };
        Assert.Equal(111, TelegramBotService.ResolveOwnerUserId(bot));
    }

    [Fact]
    public void ResolveOwnerUserId_FallsBackToLegacyChatId()
    {
        var bot = new BotSettings { Token = "t", ChatId = 333 };
        Assert.Equal(333, TelegramBotService.ResolveOwnerUserId(bot));
    }

    [Fact]
    public void ResolveOwnerUserId_MissingOrInvalid_ReturnsNull()
    {
        Assert.Null(TelegramBotService.ResolveOwnerUserId(null));
        Assert.Null(TelegramBotService.ResolveOwnerUserId(new BotSettings { Token = "t" }));
        Assert.Null(TelegramBotService.ResolveOwnerUserId(new BotSettings { Token = "t", OwnerUserId = 0 }));
        Assert.Null(TelegramBotService.ResolveOwnerUserId(new BotSettings { Token = "t", OwnerUserId = -7 }));
        Assert.Null(TelegramBotService.ResolveOwnerUserId(new BotSettings { Token = "t", ChatId = -1 }));
    }

    [Fact]
    public void IsAuthorized_OwnerInPrivateChat_IsAllowed()
    {
        Assert.True(TelegramBotService.IsAuthorizedForCommands(42, 42, ChatType.Private));
    }

    [Fact]
    public void IsAuthorized_DifferentSender_IsRejected()
    {
        Assert.False(TelegramBotService.IsAuthorizedForCommands(42, 43, ChatType.Private));
    }

    [Fact]
    public void IsAuthorized_GroupChat_IsRejected_EvenForOwner()
    {
        Assert.False(TelegramBotService.IsAuthorizedForCommands(42, 42, ChatType.Group));
        Assert.False(TelegramBotService.IsAuthorizedForCommands(42, 42, ChatType.Supergroup));
    }

    [Fact]
    public void IsAuthorized_MissingOwnerOrSender_IsRejected()
    {
        Assert.False(TelegramBotService.IsAuthorizedForCommands(null, 42, ChatType.Private));
        Assert.False(TelegramBotService.IsAuthorizedForCommands(42, null, ChatType.Private));
    }
}
