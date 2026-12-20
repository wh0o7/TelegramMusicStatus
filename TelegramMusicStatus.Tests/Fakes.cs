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

    public async Task<BioPublishResult> ChangeUserBioAsync(string? bio, BioUpdateKind kind,
        int? expectedGeneration = null, CancellationToken cancellationToken = default)
    {
        this.WriteAttempts++;
        if (this.FailWrites) return BioPublishResult.Failed;
        this.Writes.Add(bio);
        this.LiveBio = bio;
        var handlers = this.BioChanged;
        if (handlers is not null)
        {
            try
            {
                await handlers(bio);
            }
            catch (Exception)
            {
                // Mirror the production service: a failing state-persist handler is
                // contained and never fails the (already confirmed) write.
            }
        }

        return BioPublishResult.Updated;
    }

    public Task<string?> GetUserBioAsync()
    {
        this.GetUserBioCalls++;
        return Task.FromResult(this.LiveBio);
    }

    public Task<BioPublishResult> SetUserDefaultBioAsync(BioUpdateKind kind,
        int? expectedGeneration = null) => Task.FromResult(BioPublishResult.Unchanged);

    public Task<bool> DrainWritesAsync(TimeSpan timeout) => Task.FromResult(true);

    public Task Close() => Task.CompletedTask;
}

/// <summary>
///     Fake for the single Telegram bio boundary (ITelegramBioClient): serves a live bio,
///     records writes, and can block or fail on demand to model in-flight writes and
///     Telegram errors — no network, no tokens.
/// </summary>
internal sealed class FakeBioClient : ITelegramBioClient
{
    public List<string?> Writes { get; } = [];
    public string? Live { get; set; }

    /// <summary>Logged-in account; 0 simulates "not authenticated yet".</summary>
    public long UserId { get; set; } = 777;
    public int SetCalls { get; private set; }
    public int GetCalls { get; private set; }

    /// <summary>Invoked inside SetBioAsync before the write lands — for blocking/failing.</summary>
    public Func<string?, Task>? OnSet { get; set; }

    /// <summary>Invoked inside GetBioAsync before the value is returned — for re-entrancy.</summary>
    public Func<Task>? OnGet { get; set; }

    public async Task<string?> GetBioAsync()
    {
        this.GetCalls++;
        if (this.OnGet is not null) await this.OnGet();
        return this.Live;
    }

    public async Task SetBioAsync(string? bio)
    {
        this.SetCalls++;
        if (this.OnSet is not null) await this.OnSet(bio);
        this.Writes.Add(bio);
        this.Live = bio;
    }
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
