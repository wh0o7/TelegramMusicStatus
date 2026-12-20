using Telegram.Bot;
using Telegram.Bot.Extensions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using TelegramMusicStatus.Config;

namespace TelegramMusicStatus.Services;

/// <summary>
///     Fire-and-forget notification channel implemented by the control bot.
///     Registered in DI only when a bot token is configured.
/// </summary>
public interface IBotNotifier
{
    Task NotifyAsync(string message);
}

/// <summary>
///     Optional control bot (separate bot token, Bot API over direct HTTPS).
///     Commands: /status /current /pause /resume /setbio /reload /interval /help.
///     The owner is the explicit <c>Bot.OwnerUserId</c> (legacy: <c>Bot.ChatId</c>) —
///     there is no auto-binding: an unconfigured owner means commands stay disabled while
///     the rest of the application keeps running.
/// </summary>
internal sealed class TelegramBotService : IBotNotifier
{
    private const string HelpText = """
        Commands:
        /status - current tracking state
        /current - current track card with buttons (link, info, lyrics text, lyrics search)
        /pause - stop updating the bio
        /resume - resume updating the bio
        /setbio <text> - set the bio manually (pauses auto-updates)
        /reload - reload config.json (live settings are applied immediately)
        /interval <seconds> - set polling interval, 10-300 (saved to config)
        /help - this message
        """;

    private readonly IConfig<MainConfig> _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _pendingNotifications = [];
    private readonly object _pendingLock = new();
    private readonly TrackCardCache _cards = new();
    private readonly ILyricsClient? _lyrics;

    /// <summary>Command menu shown by Telegram clients (registered best-effort at startup).</summary>
    private static readonly BotCommand[] MenuCommands =
    [
        new() { Command = "current", Description = "Current track: link, info, lyrics" },
        new() { Command = "status", Description = "Tracking state" },
        new() { Command = "pause", Description = "Stop updating the bio" },
        new() { Command = "resume", Description = "Resume updating the bio" },
        new() { Command = "setbio", Description = "Set the bio manually" },
        new() { Command = "reload", Description = "Reload config.json" },
        new() { Command = "interval", Description = "Set polling interval (seconds)" },
        new() { Command = "help", Description = "Command list" }
    ];

    private TelegramBotClient? _bot;
    private string? _botUsername;
    private ApplicationHost? _host;
    private bool _missingOwnerLogged;

    public TelegramBotService(IConfig<MainConfig> config, ILyricsClient? lyrics = null)
    {
        this._config = config;
        this._lyrics = lyrics;
    }

    /// <summary>
    ///     Effective owner: explicit <see cref="BotSettings.OwnerUserId" /> first, legacy
    ///     <see cref="BotSettings.ChatId" /> as fallback. Non-positive ids are treated as
    ///     unconfigured (commands disabled).
    /// </summary>
    internal static long? ResolveOwnerUserId(BotSettings? bot)
    {
        if (bot is null) return null;
        var owner = bot.OwnerUserId ?? bot.ChatId;
        return owner is > 0 ? owner : null;
    }

    /// <summary>
    ///     Pure authorization rule: only the configured owner, only in a private chat.
    ///     Extracted for unit testing (no Telegram network involved).
    /// </summary>
    internal static bool IsAuthorizedForCommands(long? ownerUserId, long? senderUserId, ChatType chatType)
    {
        return ownerUserId is { } owner
               && senderUserId is { } sender
               && chatType == ChatType.Private
               && sender == owner;
    }

    public async Task NotifyAsync(string message)
    {
        var owner = ResolveOwnerUserId(this._config.Entries.Bot);
        if (this._bot is null)
        {
            // Bot not started yet (e.g. FLOOD_WAIT during startup): queue for later.
            lock (this._pendingLock)
            {
                if (this._pendingNotifications.Count < 20)
                    this._pendingNotifications.Add(message);
            }

            return;
        }

        if (owner is null) return; // notifications go to the owner only
        try
        {
            await this._bot.SendMessage(owner.Value, message);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: notification failed: {ex.Message}");
        }
    }

    internal void Bind(ApplicationHost host)
    {
        this._host = host;
    }

    internal async Task StartAsync()
    {
        var token = this._config.Entries.Bot?.Token;
        if (string.IsNullOrWhiteSpace(token)) return;

        try
        {
            this._bot = new TelegramBotClient(token, cancellationToken: this._cts.Token);
            var me = await this._bot.GetMe();
            this._botUsername = me.Username;
            await this._bot.DeleteWebhook();
            await this._bot.DropPendingUpdates();
            this._bot.OnError += this.OnError;
            this._bot.OnMessage += this.OnMessage;
            this._bot.OnUpdate += this.OnUpdate;

            try
            {
                // Menu for the owner's chat only: other users have no commands to see.
                var menuOwner = ResolveOwnerUserId(this._config.Entries.Bot);
                if (menuOwner is not null)
                    await this._bot.SetMyCommands(MenuCommands, BotCommandScope.Chat(menuOwner.Value));
            }
            catch (Exception ex)
            {
                Utils.WriteLine($"Telegram bot: command menu not registered ({ex.Message}).");
            }

            var owner = ResolveOwnerUserId(this._config.Entries.Bot);
            Utils.WriteLine(owner is null
                ? $"Telegram bot @{me.Username} started, but management commands are DISABLED: " +
                  "set Bot.OwnerUserId in config.json (your Telegram user id)."
                : $"Telegram bot @{me.Username} started. Owner user id: {owner}.");

            await this.FlushPendingNotificationsAsync();
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot failed to start ({ex.Message}). Bot disabled, the app keeps running.");
            this._bot = null;
        }
    }

    internal void Stop()
    {
        if (this._bot is not null)
        {
            this._bot.OnError -= this.OnError;
            this._bot.OnMessage -= this.OnMessage;
            this._bot.OnUpdate -= this.OnUpdate;
        }

        try
        {
            this._cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    private async Task FlushPendingNotificationsAsync()
    {
        List<string> pending;
        lock (this._pendingLock)
        {
            if (this._pendingNotifications.Count == 0) return;
            pending = [.. this._pendingNotifications];
            this._pendingNotifications.Clear();
        }

        foreach (var message in pending)
            await this.NotifyAsync(message);
    }

    private async Task OnError(Exception exception, HandleErrorSource source)
    {
        Utils.WriteLine($"Telegram bot error ({source}): {exception.Message}");
        try
        {
            // Mirrors the official example: briefly back off before the next poll.
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Delay is best-effort only.
        }
    }

    private async Task OnMessage(Message msg, UpdateType type)
    {
        try
        {
            // Editing an old "/setbio x" must not run it again.
            if (type != UpdateType.Message) return;
            if (msg.Text is not { } text) return;

            // Private chat with a real sender only; no sender → nothing to authorize.
            var sender = msg.From;
            if (sender is null) return;
            if (msg.Chat.Type != ChatType.Private) return;

            var owner = ResolveOwnerUserId(this._config.Entries.Bot);
            if (owner is null)
            {
                if (!this._missingOwnerLogged)
                {
                    this._missingOwnerLogged = true;
                    Utils.WriteLine(
                        "Telegram bot: management commands are disabled — Bot.OwnerUserId is not configured " +
                        "(set it to your Telegram user id in config.json).");
                }

                return;
            }

            // Only the configured owner, only in a private chat.
            if (!IsAuthorizedForCommands(owner, sender.Id, msg.Chat.Type)) return;
            if (this._host is null) return;
            if (!BotCommandParser.TryParse(text, this._botUsername, out var command, out var args)) return;

            switch (command)
            {
                case "/start":
                case "/help":
                    await this.ReplyAsync(owner.Value, HelpText);
                    break;
                case "/status":
                    await this.ReplyAsync(owner.Value, this._host.GetStatusText());
                    break;
                case "/current":
                    await this.SendTrackCardAsync(owner.Value);
                    break;
                case "/pause":
                    await this._host.SetManualPauseAsync(true);
                    await this.ReplyAsync(owner.Value, "⏸ Tracking paused. Send /resume to continue.");
                    break;
                case "/resume":
                    await this._host.SetManualPauseAsync(false);
                    await this.ReplyAsync(owner.Value, "▶️ Tracking resumed.");
                    break;
                case "/setbio":
                    if (string.IsNullOrWhiteSpace(args))
                    {
                        await this.ReplyAsync(owner.Value, "Usage: /setbio <text>");
                        break;
                    }

                    var setResult = await this._host.SetBioFromBotAsync(args);
                    await this.ReplyAsync(owner.Value, setResult switch
                    {
                        BioPublishResult.Updated =>
                            $"Bio set to: {args}\nAuto-updates are paused, send /resume to continue.",
                        BioPublishResult.Unchanged =>
                            $"Bio is already set to that value.\nAuto-updates are paused, send /resume to continue.",
                        BioPublishResult.Superseded =>
                            "Bio change was not applied (the app is shutting down).",
                        BioPublishResult.RateLimited =>
                            "Telegram FLOOD_WAIT — the bio change was skipped, try again later.",
                        _ => "Failed to set the bio (Telegram error) — nothing was changed."
                    });
                    break;
                case "/reload":
                    await this.ReplyAsync(owner.Value, await this._host.ReloadConfigAsync());
                    break;
                case "/interval":
                    await this.ReplyAsync(owner.Value, await this._host.SetIntervalFromBotAsync(args));
                    break;
                default:
                    await this.ReplyAsync(owner.Value, HelpText);
                    break;
            }
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: failed to handle update: {ex.Message}");
        }
    }

    private async Task SendTrackCardAsync(long chatId)
    {
        if (this._bot is null || this._host is null) return;
        var snapshot = this._host.GetCurrentTrackSnapshot();
        if (snapshot is null)
        {
            await this._bot.SendMessage(chatId, "No track has been seen yet — nothing to show.");
            return;
        }

        var cardId = this._cards.Add(snapshot);
        await this._bot.SendMessage(chatId, CurrentTrackCard.FormatSummary(snapshot),
            replyMarkup: CurrentTrackCard.BuildKeyboard(cardId));
    }

    /// <summary>Non-message updates: only the <c>/current</c> card buttons are handled.</summary>
    private async Task OnUpdate(Update update)
    {
        if (update.CallbackQuery is not { } query) return;
        try
        {
            await this.HandleCardButtonAsync(query);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: failed to handle button: {ex.Message}");
        }
    }

    private async Task HandleCardButtonAsync(CallbackQuery query)
    {
        if (this._bot is null || this._host is null) return;

        // Same rule as commands: only the configured owner, only in the private chat.
        var owner = ResolveOwnerUserId(this._config.Entries.Bot);
        var message = query.Message;
        if (message is null || !IsAuthorizedForCommands(owner, query.From.Id, message.Chat.Type))
        {
            // Stop the client's spinner; nothing is revealed or done for anyone else.
            await this._bot.AnswerCallbackQuery(query.Id);
            return;
        }

        if (!CurrentTrackCard.TryParseCallbackData(query.Data, out var action, out var cardId))
        {
            await this._bot.AnswerCallbackQuery(query.Id);
            return;
        }

        if (!this._cards.TryGet(cardId, out var snapshot))
        {
            await this._bot.AnswerCallbackQuery(query.Id, "This card has expired — send /current again.");
            return;
        }

        if (action == TrackCardAction.Refresh)
        {
            var fresh = this._host.GetCurrentTrackSnapshot();
            if (fresh is null)
            {
                await this._bot.AnswerCallbackQuery(query.Id, "Nothing to refresh.");
                return;
            }

            try
            {
                await this._bot.EditMessageText(message.Chat.Id, message.MessageId,
                    CurrentTrackCard.FormatSummary(fresh), replyMarkup: CurrentTrackCard.BuildKeyboard(cardId));
                // The buttons follow the card only once the card really shows the new track.
                this._cards.TryReplace(cardId, fresh);
                await this._bot.AnswerCallbackQuery(query.Id, "Updated.");
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("not modified",
                                                     StringComparison.OrdinalIgnoreCase))
            {
                await this._bot.AnswerCallbackQuery(query.Id, "Already up to date.");
            }
            catch (ApiRequestException ex)
            {
                // E.g. the message is too old to edit: keep the old snapshot, tell the user.
                Utils.WriteLine($"Telegram bot: card refresh failed: {ex.Message}");
                await this._bot.AnswerCallbackQuery(query.Id, "Could not update this card — send /current again.");
            }

            return;
        }

        if (action == TrackCardAction.Lyrics && this._lyrics is not null)
        {
            // The lookup is a network call: answer the button first (Telegram expects a
            // quick answer), then send the text when it arrives.
            await this._bot.AnswerCallbackQuery(query.Id, "Looking up the lyrics…");
            LyricsResult result;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                result = await this._lyrics.GetLyricsAsync(snapshot.Track, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                result = LyricsResult.Failed;
            }

            foreach (var part in CurrentTrackCard.FormatLyricsText(snapshot, result))
                await this.ReplyToCardAsync(message, part, linkPreview: false);
            return;
        }

        // Stop the client's progress spinner first, then answer under the card.
        await this._bot.AnswerCallbackQuery(query.Id);
        var text = action switch
        {
            TrackCardAction.Link => CurrentTrackCard.FormatLink(snapshot),
            TrackCardAction.Info => CurrentTrackCard.FormatInfo(snapshot),
            _ => CurrentTrackCard.FormatLyricsSearch(snapshot)
        };
        await this.ReplyToCardAsync(message, text, linkPreview: true);
    }

    private Task ReplyToCardAsync(Message card, string text, bool linkPreview)
    {
        return this._bot is null
            ? Task.CompletedTask
            : this._bot.SendMessage(card.Chat.Id, text,
                linkPreviewOptions: new LinkPreviewOptions { IsDisabled = !linkPreview },
                replyParameters: new ReplyParameters { MessageId = card.MessageId, AllowSendingWithoutReply = true });
    }

    private Task ReplyAsync(long chatId, string text)
    {
        return this._bot is null ? Task.CompletedTask : this._bot.SendMessage(chatId, text);
    }
}
