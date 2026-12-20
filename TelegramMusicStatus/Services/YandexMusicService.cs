using TelegramMusicStatus.Config;
using TelegramMusicStatus.Models;
using Yandex.Music.Api;
using Yandex.Music.Api.Common;
using Yandex.Music.Api.Common.Ynison;

namespace TelegramMusicStatus.Services;

public interface IYandexMusicService : IMusicService;

public sealed class YandexMusicService : IYandexMusicService
{
    private readonly IConfig<MainConfig> _config;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly string _deviceId = Guid.NewGuid().ToString();
    private DateTime _lastConnectAt = DateTime.MinValue;

    private static readonly TimeSpan ConnectCooldown = TimeSpan.FromSeconds(10);
    private YandexMusicApi? _api;
    private YnisonPlayer? _player;
    private AuthStorage? _storage;
    private YandexMusicState? _state;

    public YandexMusicService(IConfig<MainConfig> config)
    {
        this._config = config;
        Utils.WriteLine("Yandex Music client started!");
    }

    private async Task EnsurePlayerAsync()
    {
        await this._connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Throttle reconnect storms: a cooldown after every attempt keeps a
            // flapping connection from re-authenticating in a tight loop.
            if (IsCoolingDown(this._lastConnectAt, DateTime.UtcNow, ConnectCooldown))
            {
                Utils.WriteLine("(Yandex Music) Reconnect skipped (cooldown after a recent attempt).");
                return;
            }

            this._player?.Dispose();
            this._player = null;

            var ym = this._config.Entries.YandexMusicAccount;
            if (ym is null) return;

            // Stable device identity: reusing one DeviceId across reconnects
            // avoids registering a "new device" on every recovery.
            this._storage = new AuthStorage { DeviceId = this._deviceId };

            this._api = new YandexMusicApi();
            this._api.User.Authorize(this._storage, ym.Token);

            var auth = await this._api.User.GetUserAuthAsync(this._storage).ConfigureAwait(false);
            Utils.WriteLine($"Getting player...\n Current Yandex user is {Utils.ToJson(auth.Result.Account.Login)}");

            this._lastConnectAt = DateTime.UtcNow;
            this._player = this._api.Ynison.GetPlayer(this._storage);
            this._player.Connect();
            await Task.Delay(5000).ConfigureAwait(false);
            this._player.OnClose += this.PlayerOnOnClose;
        }
        finally
        {
            this._connectLock.Release();
        }
    }

    private void PlayerOnOnClose(YnisonPlayer player, YnisonPlayer.CloseEventArgs args)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await this.EnsurePlayerAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Utils.WriteLine($"Yandex Music reconnect error: {ex.Message}");
            }
        });
    }

    public async Task<TrackStatus> GetCurrentlyPlayingStatus()
    {
        try
        {
            if (this._api is null || this._storage is null)
                await this.EnsurePlayerAsync().ConfigureAwait(false);
            if (this._api is null || this._storage is null)
                return TrackStatus.Error;

            var userAuth = (await this._api.User.GetUserAuthAsync(this._storage).ConfigureAwait(false)).Result.Account;
            if (userAuth is null || this._player is null)
            {
                Utils.WriteLine(
                    $"(Yandex Music)   Something null: userAuth is {(userAuth is null ? "null" : "not null")}, player is {(this._player is null ? "null" : "not null")}");
                await this.EnsurePlayerAsync().ConfigureAwait(false);
            }

            if (this._player is null)
            {
                Utils.WriteLine("(Yandex Music)  PLAYER IS NULL 2-ND TIME IN A ROW!");
                return TrackStatus.Error;
            }

            var status = this._player.State.PlayerState?.Status;
            if (status is null)
            {
                await this.EnsurePlayerAsync().ConfigureAwait(false);
            }

            status = this._player.State.PlayerState?.Status;
            var track = this._player.Current;
            // Album metadata is optional: its absence (or a model without albums) must not
            // break the whole poll, so it is resolved defensively inside a local try.
            string? trackAlbum = null;
            string? trackAlbumId = null;
            try
            {
                var album = track.Albums?.FirstOrDefault();
                trackAlbum = album?.Title;
                trackAlbumId = album?.Id;
            }
            catch (Exception)
            {
            }

            var trackInfo = new TrackInfo(
                track.Title,
                string.Join(", ", track.Artists.Select(a => a.Name)),
                trackAlbum,
                track.DurationMs > 0 ? TimeSpan.FromMilliseconds(track.DurationMs) : null,
                track.Id,
                BuildTrackUrl(track.Id, trackAlbumId));
            var now = DateTime.UtcNow;

            if (status is null)
            {
                await this.EnsurePlayerAsync().ConfigureAwait(false);
                Utils.WriteLine("(Yandex Music)  STATUS IS NULL 2-ND TIME IN A ROW! " +
                                $"[STATE]:{Utils.ToJson(this._state)} [TIME_NOW]:{now}");
                return TrackStatus.Error; // no player state at all: unknown, not a stop
            }

            if (IsPausedPastEnd(status.Paused, this._state?.Id, this._state?.EstimatedFinish, track.Id, now))
            {
                // The player explicitly reports "paused" and the track's expected end has
                // passed: a provider-confirmed pause (the pre-refactor code treated this as
                // "not playing"). Reporting it as an error would block every confirmed stop.
                await this.EnsurePlayerAsync().ConfigureAwait(false);
                return TrackStatus.Paused(trackInfo);
            }

            if (this._state is not null && this._state.Id == track.Id && now > this._state.FirstSeen && now < this._state.EstimatedFinish)
                return TrackStatus.Playing(trackInfo);
            this._state = new YandexMusicState(status.Paused, track.Id, now, now.AddMilliseconds(track.DurationMs));

            return TrackStatus.Playing(trackInfo);
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Yandex Music error: {ex.Message}");
            try
            {
                await this.EnsurePlayerAsync().ConfigureAwait(false);
            }
            catch (Exception reconnectEx)
            {
                Utils.WriteLine($"Yandex Music reconnect after error failed: {reconnectEx.Message}");
            }

            return TrackStatus.Error;
        }
    }

    /// <summary>
    ///     Yandex Music keeps reporting a paused track as playing until its estimated end
    ///     (Ynison's pause flag flickers during track changes); only "paused" on the same
    ///     track past that end is taken as a real pause.
    /// </summary>
    internal static bool IsPausedPastEnd(bool paused, string? stateTrackId, DateTime? estimatedFinish,
        string? trackId, DateTime now)
    {
        return paused && stateTrackId is not null && stateTrackId == trackId &&
               estimatedFinish is { } finish && now > finish;
    }

    /// <summary>
    ///     Public web link of a Yandex Music track: the album-scoped form when the album is
    ///     known, otherwise the short <c>/track/{id}</c> form. Null without a track id.
    /// </summary>
    internal static string? BuildTrackUrl(string? trackId, string? albumId)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;
        // Some Yandex payloads carry the combined "trackId:albumId" form.
        var colon = trackId.IndexOf(':');
        if (colon > 0)
        {
            if (string.IsNullOrWhiteSpace(albumId)) albumId = trackId[(colon + 1)..];
            trackId = trackId[..colon];
        }

        var track = Uri.EscapeDataString(trackId.Trim());
        return string.IsNullOrWhiteSpace(albumId)
            ? $"https://music.yandex.ru/track/{track}"
            : $"https://music.yandex.ru/album/{Uri.EscapeDataString(albumId.Trim())}/track/{track}";
    }

    /// <summary>Reconnects are skipped while the cooldown after the last attempt is still running.</summary>
    internal static bool IsCoolingDown(DateTime lastConnectAt, DateTime now, TimeSpan cooldown)
    {
        return now - lastConnectAt < cooldown;
    }

    private record YandexMusicState(bool IsPaused, string Id, DateTime FirstSeen, DateTime EstimatedFinish);
}