using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TelegramMusicStatus.Models;

namespace TelegramMusicStatus.Services;

public enum LyricsStatus
{
    Found,
    Instrumental,
    NotFound,
    RateLimited,
    Failed
}

/// <summary>Outcome of one lyrics lookup. <c>Text</c> is set only for <see cref="LyricsStatus.Found" />.</summary>
public sealed record LyricsResult(LyricsStatus Status, string? Text = null, int? RetryAfterSeconds = null)
{
    public static readonly LyricsResult NotFound = new(LyricsStatus.NotFound);
    public static readonly LyricsResult Instrumental = new(LyricsStatus.Instrumental);
    public static readonly LyricsResult Failed = new(LyricsStatus.Failed);
}

/// <summary>Looks up the lyrics text of a track. Never throws for service/network errors.</summary>
public interface ILyricsClient
{
    Task<LyricsResult> GetLyricsAsync(TrackInfo track, CancellationToken cancellationToken = default);
}

/// <summary>
///     Lyrics from LRCLIB (https://lrclib.net) — a free, open lyrics database that needs no
///     API key or token. Only the track's title, artist, album and duration are sent, and
///     only when the owner presses the Lyrics button. Results are cached per track so repeated
///     presses never repeat the request.
/// </summary>
public sealed class LrcLibLyricsClient : ILyricsClient, IDisposable
{
    /// <summary>LRCLIB asks clients to identify themselves (no personal data is sent).</summary>
    internal const string UserAgent = "TelegramMusicStatus/1.0 (Telegram bio now-playing bot)";

    private const int CacheCapacity = 32;

    private readonly HttpClient _http;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LyricsResult> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _cacheOrder = new();

    public LrcLibLyricsClient()
        : this(new HttpClientHandler())
    {
    }

    /// <summary>Test seam: a custom handler serves canned LRCLIB answers without network.</summary>
    internal LrcLibLyricsClient(HttpMessageHandler handler)
    {
        this._http = new HttpClient(handler, disposeHandler: true);
        this._http.BaseAddress = new Uri("https://lrclib.net/");
        this._http.Timeout = TimeSpan.FromSeconds(12);
        this._http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        this._http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public void Dispose()
    {
        this._http.Dispose();
    }

    public async Task<LyricsResult> GetLyricsAsync(TrackInfo track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        var title = track.Title?.Trim();
        var artist = track.Artist?.Trim();
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(artist))
            return LyricsResult.NotFound;

        if (this.TryGetCached(track.Key, out var cached)) return cached;

        LyricsResult result;
        try
        {
            result = await this.LookupAsync(track, title, artist, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Network error, timeout or an unexpected body: not cached, the next press retries.
            Utils.WriteLine($"Lyrics lookup failed: {ex.Message}");
            return LyricsResult.Failed;
        }

        // Only definite answers are cached: "not found" is retried, LRCLIB keeps growing.
        if (result.Status is LyricsStatus.Found or LyricsStatus.Instrumental)
            this.Remember(track.Key, result);
        return result;
    }

    private async Task<LyricsResult> LookupAsync(TrackInfo track, string title, string artist,
        CancellationToken ct)
    {
        // 1. Exact signature match (title + artist, plus album/duration when known).
        using (var response = await this._http.GetAsync(LyricsMatching.BuildGetQuery(track), ct)
                   .ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var record = await ReadJsonAsync<LrcLibRecord>(response, ct).ConfigureAwait(false);
                var exact = LyricsMatching.ToResult(record);
                if (exact.Status != LyricsStatus.NotFound) return exact;
            }
            else if (IsRateLimit(response.StatusCode) || (int)response.StatusCode >= 500)
            {
                return ErrorResult(response);
            }
            // Any other 4xx (404, or a rejected incomplete signature): fall through to search.
        }

        // 2. Keyword search (first artist only — providers join several with ", "), then
        //    a strict pick: same title and, when known, a duration within a few seconds.
        using (var response = await this._http.GetAsync(LyricsMatching.BuildSearchQuery(title, artist), ct)
                   .ConfigureAwait(false))
        {
            if (response.StatusCode != HttpStatusCode.OK) return ErrorResult(response);
            var records = await ReadJsonAsync<List<LrcLibRecord>>(response, ct).ConfigureAwait(false);
            return LyricsMatching.ChooseFromSearch(records ?? [], title, artist, track.Duration);
        }
    }

    private static LyricsResult ErrorResult(HttpResponseMessage response)
    {
        if (IsRateLimit(response.StatusCode))
        {
            var retry = response.Headers.RetryAfter?.Delta is { } delta ? (int)Math.Ceiling(delta.TotalSeconds) : (int?)null;
            return new LyricsResult(LyricsStatus.RateLimited, RetryAfterSeconds: retry);
        }

        Utils.WriteLine($"Lyrics lookup: LRCLIB answered {(int)response.StatusCode}.");
        return LyricsResult.Failed;
    }

    private static bool IsRateLimit(HttpStatusCode status)
    {
        return status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private bool TryGetCached(string key, out LyricsResult result)
    {
        lock (this._cacheLock)
        {
            return this._cache.TryGetValue(key, out result!);
        }
    }

    private void Remember(string key, LyricsResult result)
    {
        lock (this._cacheLock)
        {
            if (this._cache.TryAdd(key, result)) this._cacheOrder.Enqueue(key);
            while (this._cacheOrder.Count > CacheCapacity)
                this._cache.Remove(this._cacheOrder.Dequeue());
        }
    }
}

/// <summary>One LRCLIB lyrics record (fields per https://lrclib.net/docs#lyrics-record-fields).</summary>
internal sealed record LrcLibRecord(
    [property: JsonPropertyName("trackName")] string? TrackName,
    [property: JsonPropertyName("artistName")] string? ArtistName,
    [property: JsonPropertyName("duration")] double? Duration,
    [property: JsonPropertyName("instrumental")] bool Instrumental,
    [property: JsonPropertyName("plainLyrics")] string? PlainLyrics,
    [property: JsonPropertyName("syncedLyrics")] string? SyncedLyrics);

/// <summary>Pure query building, record matching and Telegram message splitting (unit-tested).</summary>
internal static class LyricsMatching
{
    /// <summary>Default part size (Telegram's limit is 4096; callers subtract header/footer).</summary>
    internal const int MessageBudget = 3900;

    /// <summary>At most this many messages per lookup — never flood the chat.</summary>
    internal const int MaxMessages = 3;

    private const double DurationToleranceSeconds = 3;

    private static readonly Regex LrcIdTagLine =
        new(@"^[ \t]*\[[a-z#]+:[^\]\n]*\][ \t]*\n?", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex LrcWordStamp = new(@"<\d{1,2}:\d{2}(?:[.:]\d{1,3})?>", RegexOptions.Compiled);

    private static readonly Regex LrcTimestamp =
        new(@"^([ \t]*\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\])+[ \t]?", RegexOptions.Compiled | RegexOptions.Multiline);

    public static string BuildGetQuery(TrackInfo track)
    {
        var query = new List<string>
        {
            "track_name=" + Uri.EscapeDataString(track.Title!.Trim()),
            "artist_name=" + Uri.EscapeDataString(track.Artist!.Trim())
        };
        if (!string.IsNullOrWhiteSpace(track.Album))
            query.Add("album_name=" + Uri.EscapeDataString(track.Album.Trim()));
        if (track.Duration is { } d && d.TotalSeconds is >= 1 and <= 3600)
            query.Add("duration=" + ((int)Math.Round(d.TotalSeconds)).ToString(CultureInfo.InvariantCulture));
        return "api/get?" + string.Join('&', query);
    }

    public static string BuildSearchQuery(string title, string artist)
    {
        var firstArtist = FirstArtist(artist);
        return "api/search?track_name=" + Uri.EscapeDataString(title) +
               "&artist_name=" + Uri.EscapeDataString(firstArtist);
    }

    public static LyricsResult ToResult(LrcLibRecord? record)
    {
        if (record is null) return LyricsResult.NotFound;
        if (record.Instrumental) return LyricsResult.Instrumental;
        if (!string.IsNullOrWhiteSpace(record.PlainLyrics))
            return new LyricsResult(LyricsStatus.Found, record.PlainLyrics.Trim());
        if (!string.IsNullOrWhiteSpace(record.SyncedLyrics))
        {
            var plain = StripTimestamps(record.SyncedLyrics);
            if (plain.Length > 0) return new LyricsResult(LyricsStatus.Found, plain);
        }

        return LyricsResult.NotFound;
    }

    /// <summary>
    ///     Strict pick from search results: the title must match and, when the duration is
    ///     known, be within a few seconds — a wrong song's lyrics is worse than none.
    /// </summary>
    public static LyricsResult ChooseFromSearch(IEnumerable<LrcLibRecord> records, string title, string artist,
        TimeSpan? duration)
    {
        var wanted = Normalize(title);
        var firstArtist = Normalize(FirstArtist(artist));
        var matching = records
            .Where(r => Normalize(r.TrackName) == wanted)
            // LRCLIB's artist filter is fuzzy: a cover by someone else must not be taken.
            .Where(r => Normalize(r.ArtistName).Contains(firstArtist, StringComparison.Ordinal))
            .Where(r => duration is not { } d || r.Duration is not { } rd ||
                        Math.Abs(rd - d.TotalSeconds) <= DurationToleranceSeconds)
            .ToList();

        foreach (var record in matching)
        {
            var result = ToResult(record);
            if (result.Status == LyricsStatus.Found) return result;
        }

        return matching.Any(r => r.Instrumental) ? LyricsResult.Instrumental : LyricsResult.NotFound;
    }

    /// <summary>
    ///     LRC → plain text: drops the "[mm:ss.xx]" line stamps; a timing-only line becomes an
    ///     empty line (a stanza break). Stamps never consume the line break itself.
    /// </summary>
    public static string StripTimestamps(string synced)
    {
        var text = LrcIdTagLine.Replace(synced.Replace("\r\n", "\n"), ""); // [ar:…], [offset:…]
        text = LrcWordStamp.Replace(text, ""); // enhanced LRC <mm:ss.xx> word stamps
        var lines = LrcTimestamp.Replace(text, "").Split('\n');
        return string.Join('\n', lines.Select(l => l.TrimEnd())).Trim();
    }

    /// <summary>
    ///     Splits a long text into Telegram-sized messages on line boundaries (a single
    ///     over-long line is cut hard). Returns at most <see cref="MaxMessages" /> parts and
    ///     reports whether anything was left out.
    /// </summary>
    public static (IReadOnlyList<string> Parts, bool Truncated) SplitForTelegram(string text,
        int budget = MessageBudget, int maxParts = MaxMessages)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine;
            while (line.Length > budget)
            {
                Flush();
                var cut = budget;
                if (char.IsHighSurrogate(line[cut - 1])) cut--; // never split a surrogate pair
                parts.Add(line[..cut]);
                line = line[cut..];
            }

            if (current.Length > 0 && current.Length + 1 + line.Length > budget) Flush();
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }

        Flush();
        var truncated = parts.Count > maxParts;
        return (truncated ? parts.Take(maxParts).ToList() : parts, truncated);

        void Flush()
        {
            if (current.Length == 0) return;
            parts.Add(current.ToString());
            current.Clear();
        }
    }

    private static string FirstArtist(string artist)
    {
        return artist.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? artist;
    }

    private static string Normalize(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant();
    }
}
