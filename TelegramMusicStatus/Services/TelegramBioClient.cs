using TL;
using WTelegram;

namespace TelegramMusicStatus.Services;

/// <summary>
///     The one test seam in front of Telegram: reading and writing the user bio.
///     The production adapter wraps WTelegramClient; tests substitute a fake so the
///     serialization, validation and race rules around the write are exercised without
///     any network, tokens or Telegram servers. Only this boundary is abstracted —
///     everything else stays concrete on purpose.
/// </summary>
internal interface ITelegramBioClient
{
    /// <summary>Logged-in Telegram user id; 0 while not authenticated.</summary>
    long UserId { get; }

    /// <summary>Returns the current bio from Telegram, or <c>null</c> when unreadable.</summary>
    Task<string?> GetBioAsync();

    /// <summary>Writes the bio. Throws on Telegram/network errors.</summary>
    Task SetBioAsync(string? bio);
}

/// <summary>Production adapter over WTelegramClient.</summary>
internal sealed class WTelegramBioClient : ITelegramBioClient
{
    private readonly Client _client;

    public WTelegramBioClient(Client client)
    {
        this._client = client;
    }

    public long UserId => this._client.UserId;

    public async Task<string?> GetBioAsync()
    {
        if (this._client.UserId == 0 || this._client.User?.access_hash == null)
            throw new InvalidOperationException("Cannot get current bio: user not authenticated");

        var result = await this._client.Users_GetFullUser(
            new InputUser(this._client.UserId, this._client.User.access_hash));
        return result.full_user.about;
    }

    public async Task SetBioAsync(string? bio)
    {
        await this._client.Account_UpdateProfile(about: bio);
    }
}
