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
///     The owner is the explicit <c>Bot.OwnerUserId</c> (legacy: <c>Bot.ChatId</c>) —
///     there is no auto-binding: an unconfigured owner means commands stay disabled while
///     the rest of the application keeps running.
/// </summary>
internal sealed class TelegramBotService : IBotNotifier
{
    private const string HelpText = """
        Commands:
        /status - current tracking state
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

    private TelegramBotClient? _bot;
    private string? _botUsername;
    private ApplicationHost? _host;
    private bool _missingOwnerLogged;

    public TelegramBotService(IConfig<MainConfig> config)
    {
        this._config = config;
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

    private Task ReplyAsync(long chatId, string text)
    {
        return this._bot is null ? Task.CompletedTask : this._bot.SendMessage(chatId, text);
    }
}
