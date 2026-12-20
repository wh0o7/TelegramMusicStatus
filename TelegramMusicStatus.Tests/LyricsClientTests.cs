using System.Net;
using System.Text;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     The Lyrics button: LRCLIB lookup (signature match → strict search fallback), caching,
///     rate limits and Telegram message splitting. No network: a scripted HTTP handler answers.
///     All "lyrics" here are invented placeholder lines.
/// </summary>
public class LyricsClientTests
{
    private static readonly TrackInfo Song = new("Paper Boats", "Test Artist, Guest", "Harbor",
        TimeSpan.FromSeconds(185), "sp1");

    private const string Plain = "line one\nline two\n\nline three";

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _answers = new();
        public List<HttpRequestMessage> Requests { get; } = [];

        public void Json(HttpStatusCode status, string body, Action<HttpResponseMessage>? tweak = null)
        {
            this._answers.Enqueue(_ =>
            {
                var response = new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                tweak?.Invoke(response);
                return response;
            });
        }

        public void Throw() => this._answers.Enqueue(_ => throw new HttpRequestException("no route to host"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            this.Requests.Add(request);
            if (this._answers.Count == 0) throw new InvalidOperationException("unexpected request " + request.RequestUri);
            return Task.FromResult(this._answers.Dequeue()(request));
        }
    }

    private static string Record(string track = "Paper Boats", double duration = 185, bool instrumental = false,
        string? plain = Plain, string? synced = null)
    {
        static string Str(string? v) => v is null ? "null" : System.Text.Json.JsonSerializer.Serialize(v);
        return $$"""
            {"id":1,"trackName":{{Str(track)}},"artistName":"Test Artist","albumName":"Harbor",
             "duration":{{duration.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
             "instrumental":{{(instrumental ? "true" : "false")}},"plainLyrics":{{Str(plain)}},"syncedLyrics":{{Str(synced)}}}
            """;
    }

    private const string NotFoundBody = """{"message":"Failed to find specified track","name":"TrackNotFound","statusCode":404}""";

    [Fact]
    public async Task SignatureMatch_ReturnsPlainLyrics_WithFullSignatureAndUserAgent()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.OK, Record());
        using var client = new LrcLibLyricsClient(handler);

        var result = await client.GetLyricsAsync(Song);

        Assert.Equal(new LyricsResult(LyricsStatus.Found, Plain), result);
        var request = Assert.Single(handler.Requests);
        var uri = request.RequestUri!.AbsoluteUri;
        Assert.StartsWith("https://lrclib.net/api/get?", uri);
        Assert.Contains("track_name=Paper%20Boats", uri);
        Assert.Contains("artist_name=Test%20Artist%2C%20Guest", uri);
        Assert.Contains("album_name=Harbor", uri);
        Assert.Contains("duration=185", uri);
        Assert.Contains("TelegramMusicStatus", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task NoSignatureMatch_FallsBackToStrictSearch()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.NotFound, NotFoundBody);
        handler.Json(HttpStatusCode.OK, $"[{Record("Paper Boats (Live)", plain: "wrong song")}," +
                                        $"{Record(duration: 240, plain: "wrong version")}," +
                                        $"{Record(duration: 186, plain: "the right one")}]");
        using var client = new LrcLibLyricsClient(handler);

        var result = await client.GetLyricsAsync(Song);

        Assert.Equal(new LyricsResult(LyricsStatus.Found, "the right one"), result);
        var search = handler.Requests[1].RequestUri!.AbsoluteUri;
        Assert.Contains("api/search?track_name=Paper%20Boats&artist_name=Test%20Artist", search);
        Assert.DoesNotContain("Guest", search); // first artist only
    }

    [Fact]
    public async Task SearchWithoutAStrictMatch_IsNotFound_NeverAnotherSongsLyrics()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.NotFound, NotFoundBody);
        handler.Json(HttpStatusCode.OK, $"[{Record("Other Song")},{Record(duration: 300)}," +
                                        $"{Record().Replace("\"Test Artist\"", "\"Cover Band\"")}]");
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsStatus.NotFound, (await client.GetLyricsAsync(Song)).Status);
    }

    [Fact]
    public async Task Instrumental_IsReportedAsSuch()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.OK, Record(instrumental: true, plain: null));
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsResult.Instrumental, await client.GetLyricsAsync(Song));
    }

    [Fact]
    public async Task SyncedOnly_IsTurnedIntoPlainText()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.OK, Record(plain: null,
            synced: "[ar:Test Artist]\n[offset:+100]\n[00:01.00] line <00:01.20>one\n[00:03.50]line two\n" +
                    "[00:05.00]\n[01:02.123][01:10.00] line three"));
        using var client = new LrcLibLyricsClient(handler);

        var result = await client.GetLyricsAsync(Song);

        Assert.Equal("line one\nline two\n\nline three", result.Text);
    }

    [Fact]
    public async Task IncompleteSignatureRejected_StillSearches()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.BadRequest, """{"message":"invalid"}""");
        handler.Json(HttpStatusCode.OK, $"[{Record()}]");
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsStatus.Found, (await client.GetLyricsAsync(Song)).Status);
    }

    [Fact]
    public async Task NotFound_IsNotCached_LaterAdditionsAreSeen()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.NotFound, NotFoundBody);
        handler.Json(HttpStatusCode.OK, "[]");
        handler.Json(HttpStatusCode.OK, Record());
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsStatus.NotFound, (await client.GetLyricsAsync(Song)).Status);
        Assert.Equal(LyricsStatus.Found, (await client.GetLyricsAsync(Song)).Status);
    }

    [Fact]
    public async Task FoundLyrics_AreCached_NoSecondRequest()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.OK, Record());
        using var client = new LrcLibLyricsClient(handler);

        await client.GetLyricsAsync(Song);
        var again = await client.GetLyricsAsync(Song);

        Assert.Equal(LyricsStatus.Found, again.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RateLimit_ReportsRetryAfter_AndIsNotCached()
    {
        var handler = new ScriptedHandler();
        handler.Json(HttpStatusCode.TooManyRequests, """{"message":"Too many requests"}""",
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(42)));
        handler.Json(HttpStatusCode.OK, Record());
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(new LyricsResult(LyricsStatus.RateLimited, RetryAfterSeconds: 42), await client.GetLyricsAsync(Song));
        Assert.Equal(LyricsStatus.Found, (await client.GetLyricsAsync(Song)).Status); // retried, not cached
    }

    [Fact]
    public async Task NetworkError_IsFailed_NotThrown()
    {
        var handler = new ScriptedHandler();
        handler.Throw();
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsResult.Failed, await client.GetLyricsAsync(Song));
    }

    [Fact]
    public async Task MissingArtistOrTitle_SendsNoRequest()
    {
        var handler = new ScriptedHandler();
        using var client = new LrcLibLyricsClient(handler);

        Assert.Equal(LyricsResult.NotFound, await client.GetLyricsAsync(new TrackInfo("Only Title", null)));
        Assert.Equal(LyricsResult.NotFound, await client.GetLyricsAsync(new TrackInfo(" ", "Artist")));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void GetQuery_SkipsOutOfRangeDuration()
    {
        var query = LyricsMatching.BuildGetQuery(new TrackInfo("T", "A", Duration: TimeSpan.FromHours(2)));

        Assert.DoesNotContain("duration", query);
        Assert.DoesNotContain("album_name", query);
    }

    // --- Telegram output -----------------------------------------------------------------

    [Fact]
    public void Split_KeepsLinesTogether_AndCapsTheNumberOfMessages()
    {
        var text = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"line {i:000}")); // 8 chars + \n

        var (parts, truncated) = LyricsMatching.SplitForTelegram(text, budget: 100, maxParts: 3);

        Assert.True(truncated);
        Assert.Equal(3, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length <= 100));
        Assert.StartsWith("line 001", parts[0]);
        Assert.All(parts, p => Assert.Matches(@"^(line \d{3}\n?)+$", p)); // no line split in half
    }

    [Fact]
    public void Split_HardCutsAnOverlongLine_NeverInsideASurrogatePair()
    {
        var line = new string('x', 9) + "🎵" + new string('y', 20);

        var (parts, truncated) = LyricsMatching.SplitForTelegram(line, budget: 10, maxParts: 10);

        Assert.False(truncated);
        Assert.Equal(line, string.Concat(parts));
        Assert.All(parts, p => Assert.False(char.IsHighSurrogate(p[^1])));
    }

    [Fact]
    public void LyricsMessages_HaveHeaderAndSource()
    {
        var snapshot = new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing);

        var messages = CurrentTrackCard.FormatLyricsText(snapshot, new LyricsResult(LyricsStatus.Found, Plain));

        var single = Assert.Single(messages);
        Assert.StartsWith("📝 Test Artist, Guest - Paper Boats\n\nline one", single);
        Assert.EndsWith("Source: LRCLIB", single);
    }

    [Fact]
    public void LyricsMessages_NotFoundOrFailed_FallBackToTheSearchLink()
    {
        var snapshot = new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing);

        Assert.Contains("https://genius.com/search?q=",
            Assert.Single(CurrentTrackCard.FormatLyricsText(snapshot, LyricsResult.NotFound)));
        Assert.Contains("https://genius.com/search?q=",
            Assert.Single(CurrentTrackCard.FormatLyricsText(snapshot, LyricsResult.Failed)));
        Assert.Contains("instrumental",
            Assert.Single(CurrentTrackCard.FormatLyricsText(snapshot, LyricsResult.Instrumental)));
        Assert.Contains("42s", Assert.Single(CurrentTrackCard.FormatLyricsText(snapshot,
            new LyricsResult(LyricsStatus.RateLimited, RetryAfterSeconds: 42))));
    }

    [Fact]
    public void LyricsMessages_LongTitleAndText_NeverExceedTelegramLimit()
    {
        var longTitle = new TrackInfo(new string('t', 1000), new string('a', 1000));
        var snapshot = new TrackCardSnapshot(longTitle, "Spotify", TrackCardStatus.Playing);
        var text = string.Join('\n', Enumerable.Repeat(new string('z', 90), 43)); // ~3.9k: one part

        var messages = CurrentTrackCard.FormatLyricsText(snapshot, new LyricsResult(LyricsStatus.Found, text));

        Assert.All(messages, m => Assert.True(m.Length <= 4096, $"Length {m.Length}"));
    }

    [Fact]
    public void LyricsMessages_TooLong_AreSplitAndMarkedAsCut()
    {
        var snapshot = new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing);
        var huge = string.Join('\n', Enumerable.Repeat(new string('z', 100), 200)); // ~20k chars

        var messages = CurrentTrackCard.FormatLyricsText(snapshot, new LyricsResult(LyricsStatus.Found, huge));

        Assert.Equal(LyricsMatching.MaxMessages, messages.Count);
        Assert.All(messages, m => Assert.True(m.Length <= 4096, $"Length {m.Length}"));
        Assert.Contains("the rest is cut", messages[^1]);
    }
}
