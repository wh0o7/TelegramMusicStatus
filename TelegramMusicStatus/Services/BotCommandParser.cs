namespace TelegramMusicStatus.Services;

/// <summary>
///     Parses incoming bot messages into commands ("/status", "/setbio@MyBot text", ...).
/// </summary>
public static class BotCommandParser
{
    /// <summary>
    ///     Tries to parse <paramref name="text" /> as a bot command.
    ///     Commands addressed to another bot ("/cmd@OtherBot") are rejected.
    /// </summary>
    public static bool TryParse(string? text, string? botUsername, out string command, out string args)
    {
        command = string.Empty;
        args = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text[0] != '/') return false;

        var space = 0;
        while (space < text.Length && !char.IsWhiteSpace(text[space])) space++;
        command = text[..space].ToLowerInvariant();
        args = text[space..].TrimStart();

        var at = command.LastIndexOf('@');
        if (at > 0)
        {
            var target = command[(at + 1)..];
            if (botUsername is null || !target.Equals(botUsername, StringComparison.OrdinalIgnoreCase))
                return false;
            command = command[..at];
        }

        return command.Length > 1;
    }
}
