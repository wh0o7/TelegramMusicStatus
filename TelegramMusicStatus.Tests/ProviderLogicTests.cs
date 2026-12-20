using TelegramMusicStatus.Services;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Feasible provider regressions that do not require network access: the Last.fm
///     transition grace and the Yandex reconnect cooldown are pure time-window checks.
///     (Spotify 401 re-login lives inside the concrete WTelegramClient authentication path
///     and cannot be exercised without a real session — covered by code review instead.)
/// </summary>
public class ProviderLogicTests
{
    [Fact]
    public void LastFmGrace_WithinWindow_ReportsPlaying()
    {
        var lastNowPlaying = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var grace = TimeSpan.FromSeconds(15);

        Assert.True(LastFmService.IsWithinTransitionGrace(lastNowPlaying, lastNowPlaying.AddSeconds(10), grace));
        Assert.True(LastFmService.IsWithinTransitionGrace(lastNowPlaying, lastNowPlaying.AddSeconds(15), grace));
    }

    [Fact]
    public void LastFmGrace_AfterWindow_ReportsStop()
    {
        var lastNowPlaying = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var grace = TimeSpan.FromSeconds(15);

        Assert.False(LastFmService.IsWithinTransitionGrace(lastNowPlaying, lastNowPlaying.AddSeconds(16), grace));
    }

    [Fact]
    public void LastFmGrace_NeverSeenTrack_IsNotPlaying()
    {
        Assert.False(LastFmService.IsWithinTransitionGrace(DateTime.MinValue, DateTime.UtcNow, TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void YandexCooldown_SkipsReconnectDuringWindow()
    {
        var lastConnect = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var cooldown = TimeSpan.FromSeconds(10);

        Assert.True(YandexMusicService.IsCoolingDown(lastConnect, lastConnect.AddSeconds(9), cooldown));
        Assert.False(YandexMusicService.IsCoolingDown(lastConnect, lastConnect.AddSeconds(10), cooldown));
        // Never connected (MinValue) must NOT be cooling down — the first connect goes through.
        Assert.False(YandexMusicService.IsCoolingDown(DateTime.MinValue, DateTime.UtcNow, cooldown));
    }

    [Fact]
    public void TrackInfoKey_UsesProviderId_WhenAvailable()
    {
        var withId = new TelegramMusicStatus.Models.TrackInfo("T", "A", ProviderId: "spotify:track:1");
        var withoutId = new TelegramMusicStatus.Models.TrackInfo("T", "A");

        Assert.Equal("id:spotify:track:1", withId.Key);
        Assert.StartsWith("meta:", withoutId.Key);
        Assert.NotEqual(withId.Key, withoutId.Key);
    }

    [Fact]
    public void TrackInfoKey_IsStableForSameMetadata_AndIgnoresCasing()
    {
        var a = new TelegramMusicStatus.Models.TrackInfo("Title", "Artist", "Album", TimeSpan.FromSeconds(10));
        var b = new TelegramMusicStatus.Models.TrackInfo("  TITLE ", "artist", "ALBUM", TimeSpan.FromSeconds(10));

        // The key must not depend on the formatted bio or on cosmetic differences.
        Assert.Equal(a.Key, b.Key);
    }

    [Fact]
    public void TrackInfoKey_DifferentTracks_ProduceDifferentKeys()
    {
        var a = new TelegramMusicStatus.Models.TrackInfo("Title", "Artist");
        var b = new TelegramMusicStatus.Models.TrackInfo("Other", "Artist");

        Assert.NotEqual(a.Key, b.Key);
    }
}
