using System.Text.Json;
using System.Text.RegularExpressions;

namespace TelegramMusicStatus.Services;

public static class Utils
{
    private const int MaxCharacters = 70;
    private const string DefaultPlayingIndicator = "Now Playing:";

    public static string FormatTrackInfo(string input, string? playingIndicator = null)
    {
        var indicator = playingIndicator ?? DefaultPlayingIndicator;
        var status = $"{indicator} {input}";
        return status.Length <= MaxCharacters ? status : FormatStatus(status);
    }

    public static bool IsValidTrackInfoFormat(string input, string? playingIndicator = null)
    {
        var indicator = playingIndicator ?? DefaultPlayingIndicator;
        var pattern = $"^{Regex.Escape(indicator)} .+ - .+$";
        return Regex.IsMatch(input, pattern);
    }

    public static string FormatStatus(string input)
    {
        return input.Length <= MaxCharacters ? input : $"{input[..(MaxCharacters - 3)]}...".TrimEnd();
    }

    public static string ToJson(object? value)
    {
        return JsonSerializer.Serialize(value);
    }

    public static void WriteLine(string info)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {info}");
    }
}
