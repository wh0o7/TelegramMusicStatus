using System.Text;
using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     The interactive <c>/current</c> card: snapshot selection, texts, callback data, the
///     bounded card cache and the provider track links (pure logic, no Telegram network).
/// </summary>
public class CurrentTrackCardTests
{
    private static readonly TrackInfo Song = new("Numb", "Linkin Park", "Meteora",
        TimeSpan.FromSeconds(185), "sp1", "https://open.spotify.com/track/sp1");

    private static readonly TrackInfo Other = new("Yesterday", "The Beatles", "Help!");

    // --- snapshot selection ---------------------------------------------------

    [Fact]
    public void SelectSnapshot_Playing_ShowsLastPlayedAsPlaying()
    {
        var snapshot = CurrentTrackCard.SelectSnapshot(true, new PlayedTrack(Song, "Spotify"), null, null);

        Assert.Equal(new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing), snapshot);
    }

    [Fact]
    public void SelectSnapshot_NotPlaying_PrefersPausedTrack()
    {
        var snapshot = CurrentTrackCard.SelectSnapshot(false, new PlayedTrack(Song, "Spotify"), Other, "YandexMusic");

        Assert.Equal(new TrackCardSnapshot(Other, "YandexMusic", TrackCardStatus.Paused), snapshot);
    }

    [Fact]
    public void SelectSnapshot_NotPlayingNoPause_FallsBackToLastPlayed()
    {
        var snapshot = CurrentTrackCard.SelectSnapshot(false, new PlayedTrack(Song, "LastFm"), null, null);

        Assert.Equal(new TrackCardSnapshot(Song, "LastFm", TrackCardStatus.LastPlayed), snapshot);
    }

    [Fact]
    public void SelectSnapshot_NothingSeen_ReturnsNull()
    {
        Assert.Null(CurrentTrackCard.SelectSnapshot(false, null, null, null));
        // "Playing" without a recorded track (e.g. before the first sighting) is not invented.
        Assert.Null(CurrentTrackCard.SelectSnapshot(true, null, null, null));
    }

    // --- texts ----------------------------------------------------------------

    [Fact]
    public void FormatSummary_ShowsStateSourceAndTrack()
    {
        var text = CurrentTrackCard.FormatSummary(new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing));

        Assert.Equal("▶️ Now playing (Spotify)\nLinkin Park - Numb", text);
    }

    [Fact]
    public void FormatInfo_ListsAllFields_UnknownAsDash()
    {
        var full = CurrentTrackCard.FormatInfo(new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing));
        Assert.Contains("Title: Numb", full);
        Assert.Contains("Artist: Linkin Park", full);
        Assert.Contains("Album: Meteora", full);
        Assert.Contains("Duration: 3:05", full);
        Assert.Contains("Source: Spotify", full);

        var sparse = CurrentTrackCard.FormatInfo(
            new TrackCardSnapshot(new TrackInfo("Intro", null), "LastFm", TrackCardStatus.LastPlayed));
        Assert.Contains("Artist: —", sparse);
        Assert.Contains("Album: —", sparse);
        Assert.Contains("Duration: —", sparse);
    }

    [Fact]
    public void FormatInfo_LongDuration_UsesHours()
    {
        var mix = new TrackInfo("Mix", "DJ", Duration: TimeSpan.FromSeconds(3725));

        Assert.Contains("Duration: 1:02:05",
            CurrentTrackCard.FormatInfo(new TrackCardSnapshot(mix, "Spotify", TrackCardStatus.Playing)));
    }

    [Fact]
    public void FormatLink_WithUrl_ReturnsIt_WithoutUrl_SaysSoHonestly()
    {
        var withUrl = CurrentTrackCard.FormatLink(new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing));
        Assert.Contains("https://open.spotify.com/track/sp1", withUrl);

        var withoutUrl = CurrentTrackCard.FormatLink(new TrackCardSnapshot(Other, "LastFm", TrackCardStatus.Playing));
        Assert.Equal("No track link is available from LastFm for this track.", withoutUrl);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    [InlineData("file:///etc/passwd")]
    public void FormatLink_NonWebUrl_IsNotShown(string url)
    {
        var text = CurrentTrackCard.FormatLink(
            new TrackCardSnapshot(Song with { Url = url }, "Spotify", TrackCardStatus.Playing));

        Assert.DoesNotContain(url, text);
    }

    [Fact]
    public void LyricsSearchUrl_UsesFirstArtistAndTitle_Escaped()
    {
        var track = new TrackInfo("Кино & Co?", "Виктор Цой, Кино");

        var url = CurrentTrackCard.BuildLyricsSearchUrl(track);

        Assert.Equal("https://genius.com/search?q=" + Uri.EscapeDataString("Виктор Цой Кино & Co?"), url);
        Assert.DoesNotContain(" ", url);
        Assert.DoesNotContain("&Co", url);
    }

    [Fact]
    public void LyricsSearchUrl_NoMetadata_IsNull()
    {
        Assert.Null(CurrentTrackCard.BuildLyricsSearchUrl(new TrackInfo(null, "  ")));
        Assert.Equal("Not enough track metadata to search for lyrics.",
            CurrentTrackCard.FormatLyricsSearch(new TrackCardSnapshot(new TrackInfo("", null), "?",
                TrackCardStatus.Paused)));
    }

    // --- callback data ----------------------------------------------------------

    [Theory]
    [InlineData(TrackCardAction.Link)]
    [InlineData(TrackCardAction.Info)]
    [InlineData(TrackCardAction.Lyrics)]
    [InlineData(TrackCardAction.LyricsSearch)]
    [InlineData(TrackCardAction.Refresh)]
    public void CallbackData_RoundTrips_AndFitsTelegramLimit(TrackCardAction action)
    {
        var data = CurrentTrackCard.BuildCallbackData(action, long.MaxValue);

        Assert.True(Encoding.UTF8.GetByteCount(data) <= 64);
        Assert.True(CurrentTrackCard.TryParseCallbackData(data, out var parsed, out var id));
        Assert.Equal(action, parsed);
        Assert.Equal(long.MaxValue, id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cur:link")]
    [InlineData("cur:link:abc")]
    [InlineData("cur:link:-1")]
    [InlineData("cur:delete:1")]
    [InlineData("cur:0:1")]
    [InlineData("cur:Link:1")]
    [InlineData("other:link:1")]
    [InlineData("cur:link:1:2")]
    public void CallbackData_Malformed_IsRejected(string? data)
    {
        Assert.False(CurrentTrackCard.TryParseCallbackData(data, out _, out _));
    }

    [Fact]
    public void Keyboard_HasFiveButtons_BoundToTheCard()
    {
        var keyboard = CurrentTrackCard.BuildKeyboard(7);

        var data = keyboard.InlineKeyboard.SelectMany(row => row).Select(b => b.CallbackData).ToList();
        Assert.Equal(["cur:link:7", "cur:info:7", "cur:lyrics:7", "cur:lyricssearch:7", "cur:refresh:7"], data);
    }

    // --- card cache -------------------------------------------------------------

    [Fact]
    public void Cache_EvictsOldestBeyondCapacity()
    {
        var cache = new TrackCardCache(2);
        var a = cache.Add(new TrackCardSnapshot(Song, "S", TrackCardStatus.Playing));
        var b = cache.Add(new TrackCardSnapshot(Other, "S", TrackCardStatus.Playing));
        var c = cache.Add(new TrackCardSnapshot(Song, "L", TrackCardStatus.Paused));

        Assert.False(cache.TryGet(a, out _));
        Assert.True(cache.TryGet(b, out var bs));
        Assert.Equal(Other, bs.Track);
        Assert.True(cache.TryGet(c, out _));
        Assert.NotEqual(b, c);
    }

    [Fact]
    public void Cache_IdsDoNotRestartAfterAProcessRestart()
    {
        // A card sent before a restart must not alias a new card with the same id.
        var before = new TrackCardCache(firstId: 1_700_000_000_000).Add(new TrackCardSnapshot(Song, "S",
            TrackCardStatus.Playing));
        var afterRestart = new TrackCardCache();

        Assert.False(afterRestart.TryGet(before, out _));
        Assert.True(afterRestart.Add(new TrackCardSnapshot(Other, "S", TrackCardStatus.Playing)) > before);
    }

    [Fact]
    public void Cache_ButtonsActOnTheShownSnapshot_RefreshReplacesIt()
    {
        var cache = new TrackCardCache();
        var id = cache.Add(new TrackCardSnapshot(Song, "Spotify", TrackCardStatus.Playing));

        Assert.True(cache.TryReplace(id, new TrackCardSnapshot(Other, "LastFm", TrackCardStatus.Playing)));
        Assert.True(cache.TryGet(id, out var refreshed));
        Assert.Equal(Other, refreshed.Track);
        Assert.False(cache.TryReplace(id + 1, new TrackCardSnapshot(Song, "x", TrackCardStatus.Paused)));
    }

    // --- provider links ----------------------------------------------------------

    [Theory]
    [InlineData("123", "456", "https://music.yandex.ru/album/456/track/123")]
    [InlineData("123", null, "https://music.yandex.ru/track/123")]
    [InlineData("123:456", null, "https://music.yandex.ru/album/456/track/123")]
    [InlineData(" 123 ", " ", "https://music.yandex.ru/track/123")]
    [InlineData(null, "456", null)]
    [InlineData("", null, null)]
    public void YandexTrackUrl(string? trackId, string? albumId, string? expected)
    {
        Assert.Equal(expected, YandexMusicService.BuildTrackUrl(trackId, albumId));
    }

    [Fact]
    public void SpotifyUrl_ReadsSpotifyExternalUrl()
    {
        Assert.Equal("https://open.spotify.com/track/x",
            SpotifyMusicService.SpotifyUrl(new Dictionary<string, string> { ["spotify"] = "https://open.spotify.com/track/x" }));
        Assert.Null(SpotifyMusicService.SpotifyUrl(new Dictionary<string, string>()));
        Assert.Null(SpotifyMusicService.SpotifyUrl(null));
    }

    [Fact]
    public void TrackUrl_IsNotPartOfTheChangeDetectionKey()
    {
        var noId = new TrackInfo("Numb", "Linkin Park", "Meteora");

        Assert.Equal(noId.Key, (noId with { Url = "https://www.last.fm/music/x" }).Key);
    }
}
