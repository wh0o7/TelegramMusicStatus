using System.Globalization;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

/// <summary>What the card says about the track it shows.</summary>
public enum TrackCardStatus
{
    Playing,
    Paused,
    LastPlayed
}

/// <summary>The track shown on one <c>/current</c> card; buttons act on this snapshot.</summary>
public sealed record TrackCardSnapshot(TrackInfo Track, string Source, TrackCardStatus Status);

/// <summary>Button actions of a <c>/current</c> card.</summary>
public enum TrackCardAction
{
    Link,
    Info,
    Lyrics,
    LyricsSearch,
    Refresh
}

/// <summary>
///     Pure formatting and callback-data logic of the interactive <c>/current</c> card
///     (no Telegram network involved, unit-testable).
/// </summary>
public static class CurrentTrackCard
{
    private const string CallbackPrefix = "cur";
    private const string Unknown = "—";
    private const int TelegramMessageLimit = 4096;

    /// <summary>
    ///     Chooses what <c>/current</c> shows: the playing track, otherwise the paused one,
    ///     otherwise the last track seen playing; null when nothing was seen yet.
    /// </summary>
    public static TrackCardSnapshot? SelectSnapshot(bool isPlaying, PlayedTrack? lastPlayed,
        TrackInfo? pausedTrack, string? pausedSource)
    {
        if (isPlaying && lastPlayed is not null)
            return new TrackCardSnapshot(lastPlayed.Track, lastPlayed.Source, TrackCardStatus.Playing);
        if (pausedTrack is not null)
            return new TrackCardSnapshot(pausedTrack, pausedSource ?? "?", TrackCardStatus.Paused);
        return lastPlayed is null
            ? null
            : new TrackCardSnapshot(lastPlayed.Track, lastPlayed.Source, TrackCardStatus.LastPlayed);
    }

    public static string FormatSummary(TrackCardSnapshot snapshot)
    {
        var header = snapshot.Status switch
        {
            TrackCardStatus.Playing => "▶️ Now playing",
            TrackCardStatus.Paused => "⏸ Paused",
            _ => "⏹ Last played"
        };
        var name = snapshot.Track.FallbackTitle;
        return $"{header} ({snapshot.Source})\n{(name.Length > 0 ? name : "Unknown track")}";
    }

    public static string FormatInfo(TrackCardSnapshot snapshot)
    {
        var track = snapshot.Track;
        return string.Join('\n',
            "ℹ️ Track info",
            $"Title: {OrUnknown(track.Title)}",
            $"Artist: {OrUnknown(track.Artist)}",
            $"Album: {OrUnknown(track.Album)}",
            $"Duration: {FormatDuration(track.Duration)}",
            $"Source: {snapshot.Source}");
    }

    public static string FormatLink(TrackCardSnapshot snapshot)
    {
        return IsWebUrl(snapshot.Track.Url)
            ? $"🔗 {snapshot.Track.FallbackTitle}\n{snapshot.Track.Url}"
            : $"No track link is available from {snapshot.Source} for this track.";
    }

    public static string FormatLyricsSearch(TrackCardSnapshot snapshot)
    {
        var url = BuildLyricsSearchUrl(snapshot.Track);
        return url is null
            ? "Not enough track metadata to search for lyrics."
            : $"🔎 Lyrics search for {snapshot.Track.FallbackTitle}:\n{url}";
    }

    /// <summary>
    ///     Messages answering the Lyrics button: the text itself (split to Telegram's limit,
    ///     at most a few messages) or an honest status plus the search link as a fallback.
    /// </summary>
    public static IReadOnlyList<string> FormatLyricsText(TrackCardSnapshot snapshot, LyricsResult result)
    {
        var name = snapshot.Track.FallbackTitle;
        switch (result.Status)
        {
            case LyricsStatus.Found when !string.IsNullOrWhiteSpace(result.Text):
            {
                // Header and footer are budgeted out of Telegram's 4096-char limit, so even a
                // single part carrying both (and a very long title) always fits.
                var header = $"📝 {BioFormatter.TruncateToCharBudget(name, 200)}\n\n";
                const string footer = "\n\n… (too long for the chat, the rest is cut)\nSource: LRCLIB";
                var budget = TelegramMessageLimit - header.Length - footer.Length - 16;
                var (parts, truncated) = LyricsMatching.SplitForTelegram(result.Text, budget);
                var messages = parts.ToList();
                messages[0] = header + messages[0];
                messages[^1] += truncated ? footer : "\n\nSource: LRCLIB";
                return messages;
            }
            case LyricsStatus.Instrumental:
                return [$"🎼 {name} is an instrumental — there are no lyrics."];
            case LyricsStatus.RateLimited:
                return [result.RetryAfterSeconds is { } s
                    ? $"The lyrics service is busy (rate limit) — try again in {s}s."
                    : "The lyrics service is busy (rate limit) — try again later."];
            case LyricsStatus.Failed:
                return ["Could not reach the lyrics service (LRCLIB).\n" + FormatLyricsSearch(snapshot)];
            default:
                return ["No lyrics found for this track on LRCLIB.\n" + FormatLyricsSearch(snapshot)];
        }
    }

    /// <summary>
    ///     Genius search link for the track's lyrics (a search page: direct lyrics pages need
    ///     an API token). Null when there is neither a title nor an artist.
    /// </summary>
    public static string? BuildLyricsSearchUrl(TrackInfo track)
    {
        var query = string.Join(' ',
            new[] { FirstArtist(track.Artist), track.Title?.Trim() }.Where(p => !string.IsNullOrEmpty(p)));
        return query.Length == 0 ? null : "https://genius.com/search?q=" + Uri.EscapeDataString(query);
    }

    public static InlineKeyboardMarkup BuildKeyboard(long cardId)
    {
        return new InlineKeyboardMarkup(new[]
        {
            new[]
            {
                InlineKeyboardButton.WithCallbackData("🔗 Link", BuildCallbackData(TrackCardAction.Link, cardId)),
                InlineKeyboardButton.WithCallbackData("ℹ️ Info", BuildCallbackData(TrackCardAction.Info, cardId))
            },
            new[]
            {
                InlineKeyboardButton.WithCallbackData("📝 Lyrics", BuildCallbackData(TrackCardAction.Lyrics, cardId)),
                InlineKeyboardButton.WithCallbackData("🔎 Lyrics search",
                    BuildCallbackData(TrackCardAction.LyricsSearch, cardId))
            },
            new[]
            {
                InlineKeyboardButton.WithCallbackData("🔄 Refresh",
                    BuildCallbackData(TrackCardAction.Refresh, cardId))
            }
        });
    }

    public static string BuildCallbackData(TrackCardAction action, long cardId)
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"{CallbackPrefix}:{action.ToString().ToLowerInvariant()}:{cardId}");
    }

    public static bool TryParseCallbackData(string? data, out TrackCardAction action, out long cardId)
    {
        action = default;
        cardId = 0;
        if (string.IsNullOrEmpty(data)) return false;
        var parts = data.Split(':');
        return parts.Length == 3
               && parts[0] == CallbackPrefix
               && parts[1].Length > 0 && char.IsLower(parts[1][0])
               && Enum.TryParse(parts[1], true, out action)
               && Enum.IsDefined(action)
               && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out cardId);
    }

    private static string? FirstArtist(string? artist)
    {
        // Providers join several artists with ", "; the first one gives the best search hits.
        var first = artist?.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    private static bool IsWebUrl(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    private static string OrUnknown(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? Unknown : value.Trim();
    }

    private static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } d || d <= TimeSpan.Zero) return Unknown;
        return d.TotalHours >= 1
            ? d.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : d.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>
///     Bounded, thread-safe store of the snapshots shown on recent <c>/current</c> cards.
///     The oldest card is evicted first; its buttons then answer "expired".
/// </summary>
public sealed class TrackCardCache
{
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly Queue<long> _order = new();
    private readonly Dictionary<long, TrackCardSnapshot> _snapshots = new();
    private long _nextId;

    public TrackCardCache(int capacity = 32, long? firstId = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this._capacity = capacity;
        // Ids continue from the process start time (ms), so a card sent before a restart
        // never collides with a new one: its buttons answer "expired" instead of acting on
        // a different track.
        this._nextId = (firstId ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - 1;
    }

    public long Add(TrackCardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (this._lock)
        {
            var id = ++this._nextId;
            this._snapshots[id] = snapshot;
            this._order.Enqueue(id);
            while (this._order.Count > this._capacity)
                this._snapshots.Remove(this._order.Dequeue());
            return id;
        }
    }

    /// <summary>Replaces the snapshot of an existing card (Refresh). False if it expired.</summary>
    public bool TryReplace(long id, TrackCardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (this._lock)
        {
            if (!this._snapshots.ContainsKey(id)) return false;
            this._snapshots[id] = snapshot;
            return true;
        }
    }

    public bool TryGet(long id, out TrackCardSnapshot snapshot)
    {
        lock (this._lock)
        {
            return this._snapshots.TryGetValue(id, out snapshot!);
        }
    }
}
