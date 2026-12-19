using System.Text.Json.Nodes;
using Telegram.Bot;
using Telegram.Bot.Extensions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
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
///     Commands: /status /pause /resume /setbio /reload /interval /help.
///     The first /start in a private chat binds the owner; only the owner is served.
/// </summary>
internal sealed class TelegramBotService : IBotNotifier
{
    private const string HelpText = """
        Commands:
        /status - current tracking state
        /pause - stop updating the bio
        /resume - resume updating the bio
        /setbio <text> - set the bio manually (pauses auto-updates)
        /reload - reload config.json (intervals, indicator, owner...)
        /interval <seconds> - set polling interval, 10-300 (saved to config)
        /help - this message
        """;

    private readonly IConfig<MainConfig> _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _pendingNotifications = [];
    private readonly object _pendingLock = new();

    private TelegramBotClient? _bot;
    private string? _botUsername;
    private ApplicationHost? _host;

    public TelegramBotService(IConfig<MainConfig> config)
    {
        this._config = config;
    }

    public async Task NotifyAsync(string message)
    {
        var owner = this._config.Entries.Bot?.ChatId;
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

        if (owner is null) return;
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

            var owner = this._config.Entries.Bot?.ChatId;
            Utils.WriteLine(owner is null
                ? $"Telegram bot @{me.Username} started. Send /start to it to bind your chat."
                : $"Telegram bot @{me.Username} started. Owner chat: {owner}.");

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
            if (msg.Text is not { } text) return;
            var chatId = msg.Chat.Id;

            var owner = this._config.Entries.Bot?.ChatId;
            if (owner is null)
            {
                // Not bound yet: only a private /start claims ownership.
                if (msg.Chat.Type == ChatType.Private &&
                    BotCommandParser.TryParse(text, this._botUsername, out var bindCommand, out _) &&
                    bindCommand == "/start")
                {
                    await this.BindOwnerAsync(chatId);
                }

                return;
            }

            if (chatId != owner.Value) return; // ignore everyone else
            if (this._host is null) return;
            if (!BotCommandParser.TryParse(text, this._botUsername, out var command, out var args)) return;

            switch (command)
            {
                case "/start":
                case "/help":
                    await this.ReplyAsync(chatId, HelpText);
                    break;
                case "/status":
                    await this.ReplyAsync(chatId, this._host.GetStatusText());
                    break;
                case "/pause":
                    this._host.SetManualPause(true);
                    await this.ReplyAsync(chatId, "⏸ Tracking paused. Send /resume to continue.");
                    break;
                case "/resume":
                    this._host.SetManualPause(false);
                    await this.ReplyAsync(chatId, "▶️ Tracking resumed.");
                    break;
                case "/setbio":
                    if (string.IsNullOrWhiteSpace(args))
                    {
                        await this.ReplyAsync(chatId, "Usage: /setbio <text>");
                        break;
                    }

                    await this._host.SetBioFromBotAsync(args);
                    await this.ReplyAsync(chatId,
                        $"Bio set to: {args}\nAuto-updates are paused, send /resume to continue.");
                    break;
                case "/reload":
                    await this.ReplyAsync(chatId, this._host.ReloadConfig());
                    break;
                case "/interval":
                    await this.ReplyAsync(chatId, this._host.SetIntervalFromBot(args));
                    break;
                default:
                    await this.ReplyAsync(chatId, HelpText);
                    break;
            }
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Telegram bot: failed to handle update: {ex.Message}");
        }
    }

    private async Task BindOwnerAsync(long chatId)
    {
        ConfigPatcher.Patch(config =>
        {
            if (config["Bot"] is not JsonObject bot)
            {
                bot = new JsonObject();
                config["Bot"] = bot;
            }

            bot["ChatId"] = chatId;
        });
        this._config.Reload();
        Utils.WriteLine($"Telegram bot: owner chat bound: {chatId} (saved to config.json).");
        await this.ReplyAsync(chatId,
            "✅ You are now the bot owner (saved to config.json).\nSend /help for commands.");
    }

    private Task ReplyAsync(long chatId, string text)
    {
        return this._bot is null ? Task.CompletedTask : this._bot.SendMessage(chatId, text);
    }
}
