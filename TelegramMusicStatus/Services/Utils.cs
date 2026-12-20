using System.Text.Json;
using System.Text.RegularExpressions;

namespace TelegramMusicStatus.Services;

public static class Utils
{
    /// <summary>Fallback indicator used when <c>PlayingIndicator</c> is not configured.</summary>
    public const string DefaultPlayingIndicator = "Now Playing:";

    private const string LogFilePath = "./telegram-status.log";
    private const long MaxLogBytes = 5 * 1024 * 1024;

    private static readonly object LogLock = new();

    /// <summary>
    ///     Legacy status line: <c>{indicator} {artist} - {title}</c>, capped at 70 chars with
    ///     a grapheme-safe ellipsis (see <see cref="BioFormatter.ApplyLengthLimit" />).
    /// </summary>
    public static string FormatTrackInfo(string input, string? playingIndicator = null)
    {
        var indicator = playingIndicator ?? DefaultPlayingIndicator;
        var status = $"{indicator} {input}";
        return BioFormatter.ApplyLengthLimit(status);
    }

    public static bool IsValidTrackInfoFormat(string input, string? playingIndicator = null)
    {
        var indicator = playingIndicator ?? DefaultPlayingIndicator;
        var pattern = $"^{Regex.Escape(indicator)} .+ - .+$";
        return Regex.IsMatch(input, pattern);
    }

    public static string FormatStatus(string input)
    {
        return BioFormatter.ApplyLengthLimit(input);
    }

    public static string ToJson(object? value)
    {
        return JsonSerializer.Serialize(value);
    }

    /// <summary>
    ///     Writes a timestamped line to the console and to telegram-status.log
    ///     (rotated at 5 MB). Logging failures never break the application.
    /// </summary>
    public static void WriteLine(string info)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {info}";
        Console.WriteLine(line);
        try
        {
            lock (LogLock)
            {
                var file = new FileInfo(LogFilePath);
                if (file.Exists && file.Length > MaxLogBytes)
                {
                    var old = LogFilePath + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(LogFilePath, old);
                }

                File.AppendAllText(LogFilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Read-only filesystem, lock contention, etc. — console output already happened.
        }
    }
}
