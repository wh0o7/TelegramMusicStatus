using TelegramMusicStatus.Models;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus.Tests;

/// <summary>In-memory ITelegramStatusService: records writes, serves a live bio, no network.</summary>
internal sealed class FakeTelegramStatusService : ITelegramStatusService
{
    public List<string?> Writes { get; } = [];
    public string? LiveBio { get; set; }
    public int GetUserBioCalls { get; private set; }
    public int WriteAttempts { get; private set; }
    public bool FailWrites { get; set; }
    public long UserId { get; set; } = 777;

    public event Func<string?, Task>? BioChanged;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task<bool> ChangeUserBio(string? bio)
    {
        this.WriteAttempts++;
        if (this.FailWrites) return false;
        this.Writes.Add(bio);
        this.LiveBio = bio;
        var handlers = this.BioChanged;
        if (handlers is not null)
            await handlers(bio);
        return true;
    }

    public Task<string?> GetUserBioAsync()
    {
        this.GetUserBioCalls++;
        return Task.FromResult(this.LiveBio);
    }

    public Task SetUserDefaultBio() => Task.CompletedTask;

    public Task Close() => Task.CompletedTask;
}

/// <summary>
///     Scriptable music source: one queued answer (or exception) per poll. Implements the
///     three provider marker interfaces so it can stand in for any source.
/// </summary>
internal sealed class FakeMusicService : IMusicService, ISpotifyMusicService, ILastFmService, IYandexMusicService
{
    private readonly Queue<Func<Task<TrackStatus>>> _script = new();

    public void Enqueue(TrackStatus status) => this._script.Enqueue(() => Task.FromResult(status));

    public void EnqueueThrow(string message) =>
        this._script.Enqueue(() => throw new InvalidOperationException(message));

    public void Enqueue(Func<Task<TrackStatus>> answer) => this._script.Enqueue(answer);

    public Task<TrackStatus> GetCurrentlyPlayingStatus()
    {
        if (this._script.Count == 0) return Task.FromResult(TrackStatus.Nothing);
        return this._script.Dequeue()();
    }
}

internal static class TestConfig
{
    /// <summary>Builds a MainConfig from a JSON fragment (positional record friendly).</summary>
    public static TelegramMusicStatus.Config.MainConfig FromJson(string json)
    {
        return System.Text.Json.JsonSerializer.Deserialize<TelegramMusicStatus.Config.MainConfig>(json)!;
    }

    /// <summary>Minimal valid config; <paramref name="extraProperties" /> is spliced in as extra top-level keys.</summary>
    public static TelegramMusicStatus.Config.MainConfig Basic(string extraProperties = "")
    {
        const string baseJson = """
            {
              "TelegramAccount": { "ApiId": "1", "ApiHash": "h", "PhoneNumber": "+1" },
              "Settings": { "IsDeployed": true, "IsDefaultBioOnPause": true, "Interval": 30, "WaitInterval": 90 }
            }
            """;
        if (string.IsNullOrWhiteSpace(extraProperties))
            return FromJson(baseJson);

        var insertAt = baseJson.LastIndexOf('}');
        var trimmed = extraProperties.Trim().TrimStart(',').TrimEnd();
        return FromJson(baseJson[..insertAt] + ",\n" + trimmed + "\n" + baseJson[insertAt..]);
    }
}
