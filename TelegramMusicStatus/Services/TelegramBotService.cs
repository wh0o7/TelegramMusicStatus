using Telegram.Bot;
using Telegram.Bot.Extensions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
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
///     Commands: /status /current /pause /resume /setbio /reload /interval /lang /help.
///     The owner is the explicit <c>Bot.OwnerUserId</c> (legacy: <c>Bot.ChatId</c>) —
///     there is no auto-binding: an unconfigured owner means commands stay disabled while
///     the rest of the application keeps running.
/// </summary>
internal sealed class TelegramBotService : IBotNotifier
{
    private const string HelpTextEn = """
        Commands:
        /status - current tracking state
        /current - current track card with buttons (link, info, lyrics text, lyrics search)
        /pause - stop updating the bio
        /resume - resume updating the bio
        /setbio <text> - set the bio manually (pauses auto-updates)
        /reload - reload config.json (live settings are applied immediately)
        /interval <seconds> - set polling interval, 10-300 (saved to config)
        /lang [en|ru] - bot language (saved to config)
        /help - this message
        """;

    private const string HelpTextRu = """
        Команды:
        /status - состояние отслеживания
        /current - карточка текущего трека с кнопками (ссылка, инфо, текст песни, поиск текста)
        /pause - перестать обновлять био
        /resume - снова обновлять био
        /setbio <текст> - задать био вручную (автообновление встанет на паузу)
        /reload - перечитать config.json (настройки применяются сразу)
        /interval <секунды> - интервал опроса, 10-300 (сохраняется в конфиг)
        /lang [en|ru] - язык бота (сохраняется в конфиг)
        /help - эта справка
        """;

    private const string LanguageCallbackPrefix = "lang:";

    private readonly IConfig<MainConfig> _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _pendingNotifications = [];
    private readonly object _pendingLock = new();
    private readonly TrackCardCache _cards = new();
    private readonly ILyricsClient? _lyrics;
    private readonly AppState? _state;

    /// <summary>Command menu shown by Telegram clients (owner's chat, in the bot language).</summary>
    internal static BotCommand[] MenuCommands(BotLanguage lang)
    {
        return
        [
            new() { Command = "current", Description = BotText.Pick(lang, "Current track: link, info, lyrics", "Текущий трек: ссылка, инфо, текст") },
            new() { Command = "status", Description = BotText.Pick(lang, "Tracking state", "Состояние отслеживания") },
            new() { Command = "pause", Description = BotText.Pick(lang, "Stop updating the bio", "Перестать обновлять био") },
            new() { Command = "resume", Description = BotText.Pick(lang, "Resume updating the bio", "Снова обновлять био") },
            new() { Command = "setbio", Description = BotText.Pick(lang, "Set the bio manually", "Задать био вручную") },
            new() { Command = "reload", Description = BotText.Pick(lang, "Reload config.json", "Перечитать config.json") },
            new() { Command = "interval", Description = BotText.Pick(lang, "Set polling interval (seconds)", "Интервал опроса (секунды)") },
            new() { Command = "lang", Description = BotText.Pick(lang, "Bot language: en / ru", "Язык бота: en / ru") },
            new() { Command = "help", Description = BotText.Pick(lang, "Command list", "Список команд") }
        ];
    }

    internal static string HelpText(BotLanguage lang)
    {
        return BotText.Pick(lang, HelpTextEn, HelpTextRu);
    }

    /// <summary>Current bot language (runtime choice or the config default).</summary>
    private BotLanguage Lang => BotText.Effective(this._state, this._config.Entries);

    private TelegramBotClient? _bot;
    private string? _botUsername;
    private ApplicationHost? _host;
    private bool _missingOwnerLogged;

    public TelegramBotService(IConfig<MainConfig> config, ILyricsClient? lyrics = null, AppState? state = null)
    {
        this._config = config;
        this._lyrics = lyrics;
        this._state = state;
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

            await this.RegisterMenuAsync();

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

    /// <summary>Menu for the owner's chat only, in the current language (best-effort).</summary>
    private async Task RegisterMenuAsync()
    {
        if (this._bot is null) return;
        try
        {
            var menuOwner = ResolveOwnerUserId(this._config.Entries.Bot);
            if (menuOwner is not null)
                await this._bot.SetMyCommands(MenuCommands(this.Lang), BotCommandScope.Chat(menuOwner.Value));
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: command menu not registered ({ex.Message}).");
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

            var lang = this.Lang;
            switch (command)
            {
                case "/start":
                case "/help":
                    await this.ReplyAsync(owner.Value, HelpText(lang));
                    break;
                case "/status":
                    await this.ReplyAsync(owner.Value, this._host.GetStatusText());
                    break;
                case "/current":
                    await this.SendTrackCardAsync(owner.Value);
                    break;
                case "/pause":
                    await this._host.SetManualPauseAsync(true);
                    await this.ReplyAsync(owner.Value, BotText.Pick(lang,
                        "⏸ Tracking paused. Send /resume to continue.",
                        "⏸ Отслеживание на паузе. Отправьте /resume, чтобы продолжить."));
                    break;
                case "/resume":
                    await this._host.SetManualPauseAsync(false);
                    await this.ReplyAsync(owner.Value,
                        BotText.Pick(lang, "▶️ Tracking resumed.", "▶️ Отслеживание возобновлено."));
                    break;
                case "/setbio":
                    if (string.IsNullOrWhiteSpace(args))
                    {
                        await this.ReplyAsync(owner.Value,
                            BotText.Pick(lang, "Usage: /setbio <text>", "Использование: /setbio <текст>"));
                        break;
                    }

                    var setResult = await this._host.SetBioFromBotAsync(args);
                    await this.ReplyAsync(owner.Value, setResult switch
                    {
                        BioPublishResult.Updated => BotText.Pick(lang,
                            $"Bio set to: {args}\nAuto-updates are paused, send /resume to continue.",
                            $"Био изменено на: {args}\nАвтообновление на паузе, отправьте /resume, чтобы продолжить."),
                        BioPublishResult.Unchanged => BotText.Pick(lang,
                            "Bio is already set to that value.\nAuto-updates are paused, send /resume to continue.",
                            "Био уже такое.\nАвтообновление на паузе, отправьте /resume, чтобы продолжить."),
                        BioPublishResult.Superseded => BotText.Pick(lang,
                            "Bio change was not applied (the app is shutting down).",
                            "Био не изменено (приложение завершает работу)."),
                        BioPublishResult.RateLimited => BotText.Pick(lang,
                            "Telegram FLOOD_WAIT — the bio change was skipped, try again later.",
                            "Telegram FLOOD_WAIT — био не изменено, попробуйте позже.") + PauseNote(lang),
                        _ => BotText.Pick(lang,
                            "Failed to set the bio (Telegram error) — nothing was changed.",
                            "Не удалось изменить био (ошибка Telegram) — ничего не изменено.") + PauseNote(lang)
                    });
                    break;
                case "/reload":
                    await this.ReplyAsync(owner.Value, await this._host.ReloadConfigAsync());
                    break;
                case "/interval":
                    await this.ReplyAsync(owner.Value, await this._host.SetIntervalFromBotAsync(args));
                    break;
                case "/lang":
                case "/language":
                    await this.HandleLanguageCommandAsync(owner.Value, args);
                    break;
                default:
                    await this.ReplyAsync(owner.Value, HelpText(lang));
                    break;
            }
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: failed to handle update: {ex.Message}");
        }
    }

    /// <summary>After a failed /setbio the pause state is unchanged — say which it is.</summary>
    private string PauseNote(BotLanguage lang)
    {
        return this._state?.ManualPause == true
            ? BotText.Pick(lang, "\nTracking stays paused — send /resume to continue.",
                "\nОтслеживание остаётся на паузе — отправьте /resume, чтобы продолжить.")
            : BotText.Pick(lang, "\nTracking continues as before.", "\nОтслеживание продолжается как раньше.");
    }

    private async Task SendTrackCardAsync(long chatId)
    {
        if (this._bot is null || this._host is null) return;
        var lang = this.Lang;
        var snapshot = this._host.GetCurrentTrackSnapshot();
        if (snapshot is null)
        {
            await this._bot.SendMessage(chatId, BotText.Pick(lang,
                "No track has been seen yet — nothing to show.", "Треков ещё не было — показывать нечего."));
            return;
        }

        var cardId = this._cards.Add(snapshot);
        await this._bot.SendMessage(chatId, CurrentTrackCard.FormatSummary(snapshot, lang),
            replyMarkup: CurrentTrackCard.BuildKeyboard(cardId, lang));
    }

    /// <summary><c>/lang</c>: no argument shows the choice as buttons; "en"/"ru" switches at once.</summary>
    private async Task HandleLanguageCommandAsync(long chatId, string args)
    {
        if (this._bot is null || this._host is null) return;
        var lang = this.Lang;
        if (string.IsNullOrWhiteSpace(args))
        {
            await this._bot.SendMessage(chatId,
                BotText.Pick(lang, $"Bot language: {BotText.DisplayName(lang)}\nChoose:",
                    $"Язык бота: {BotText.DisplayName(lang)}\nВыберите:"),
                replyMarkup: LanguageKeyboard());
            return;
        }

        if (!BotText.TryParse(args, out var requested))
        {
            await this.ReplyAsync(chatId, BotText.Pick(lang, "Usage: /lang en or /lang ru", "Использование: /lang en или /lang ru"));
            return;
        }

        await this.ReplyAsync(chatId, await this.SwitchLanguageAsync(requested));
    }

    /// <summary>Applies a language via the host (saved to config.json) and re-labels the menu.</summary>
    private async Task<string> SwitchLanguageAsync(BotLanguage requested)
    {
        var reply = await this._host!.SetLanguageFromBotAsync(requested);
        await this.RegisterMenuAsync();
        return reply;
    }

    internal static InlineKeyboardMarkup LanguageKeyboard()
    {
        return new InlineKeyboardMarkup(new[]
        {
            new[]
            {
                InlineKeyboardButton.WithCallbackData(BotText.DisplayName(BotLanguage.En),
                    LanguageCallbackPrefix + BotText.Code(BotLanguage.En)),
                InlineKeyboardButton.WithCallbackData(BotText.DisplayName(BotLanguage.Ru),
                    LanguageCallbackPrefix + BotText.Code(BotLanguage.Ru))
            }
        });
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

        if (query.Data is { } data && data.StartsWith(LanguageCallbackPrefix, StringComparison.Ordinal))
        {
            if (!BotText.TryParse(data[LanguageCallbackPrefix.Length..], out var chosen))
            {
                await this._bot.AnswerCallbackQuery(query.Id);
                return;
            }

            var reply = await this.SwitchLanguageAsync(chosen);
            await this._bot.AnswerCallbackQuery(query.Id, BotText.DisplayName(chosen));
            await this.ReplyAsync(message.Chat.Id, reply);
            return;
        }

        var lang = this.Lang;
        if (!CurrentTrackCard.TryParseCallbackData(query.Data, out var action, out var cardId))
        {
            await this._bot.AnswerCallbackQuery(query.Id);
            return;
        }

        if (!this._cards.TryGet(cardId, out var snapshot))
        {
            await this._bot.AnswerCallbackQuery(query.Id, BotText.Pick(lang,
                "This card has expired — send /current again.", "Карточка устарела — отправьте /current ещё раз."));
            return;
        }

        if (action == TrackCardAction.Refresh)
        {
            var fresh = this._host.GetCurrentTrackSnapshot();
            if (fresh is null)
            {
                await this._bot.AnswerCallbackQuery(query.Id,
                    BotText.Pick(lang, "Nothing to refresh.", "Обновлять нечего."));
                return;
            }

            try
            {
                await this._bot.EditMessageText(message.Chat.Id, message.MessageId,
                    CurrentTrackCard.FormatSummary(fresh, lang),
                    replyMarkup: CurrentTrackCard.BuildKeyboard(cardId, lang));
                // The buttons follow the card only once the card really shows the new track.
                this._cards.TryReplace(cardId, fresh);
                await this._bot.AnswerCallbackQuery(query.Id, BotText.Pick(lang, "Updated.", "Обновлено."));
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("not modified",
                                                     StringComparison.OrdinalIgnoreCase))
            {
                await this._bot.AnswerCallbackQuery(query.Id,
                    BotText.Pick(lang, "Already up to date.", "Уже актуально."));
            }
            catch (ApiRequestException ex)
            {
                // E.g. the message is too old to edit: keep the old snapshot, tell the user.
                Utils.WriteLine($"Telegram bot: card refresh failed: {ex.Message}");
                await this._bot.AnswerCallbackQuery(query.Id, BotText.Pick(lang,
                    "Could not update this card — send /current again.",
                    "Не удалось обновить карточку — отправьте /current ещё раз."));
            }

            return;
        }

        if (action == TrackCardAction.Lyrics && this._lyrics is not null)
        {
            // The lookup is a network call: answer the button first (Telegram expects a
            // quick answer), then send the text when it arrives.
            await this._bot.AnswerCallbackQuery(query.Id,
                BotText.Pick(lang, "Looking up the lyrics…", "Ищу текст…"));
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

            foreach (var part in CurrentTrackCard.FormatLyricsText(snapshot, result, lang))
                await this.ReplyToCardAsync(message, part, linkPreview: false);
            return;
        }

        // Stop the client's progress spinner first, then answer under the card.
        await this._bot.AnswerCallbackQuery(query.Id);
        var text = action switch
        {
            TrackCardAction.Link => CurrentTrackCard.FormatLink(snapshot, lang),
            TrackCardAction.Info => CurrentTrackCard.FormatInfo(snapshot, lang),
            _ => CurrentTrackCard.FormatLyricsSearch(snapshot, lang)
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
