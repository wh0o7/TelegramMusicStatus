namespace TelegramMusicStatus.Config;

public interface IConfig<T>
{
    /// <summary>Latest published configuration snapshot.</summary>
    T Entries { get; }

    /// <summary>
    ///     Atomically swaps in a new snapshot. Readers of <see cref="Entries" /> always see
    ///     either the old or the new complete configuration, never a partial update.
    /// </summary>
    void Publish(T newEntries);
}

/// <summary>
///     In-memory holder for the current configuration snapshot. File loading lives in
///     <c>ConfigStore</c>; <see cref="Publish" /> is the single place where a validated
///     snapshot becomes visible to the running application (used by startup and /reload).
/// </summary>
public sealed class Config<T> : IConfig<T> where T : class
{
    private T _entries;

    public Config(T initialEntries)
    {
        this._entries = initialEntries ?? throw new ArgumentNullException(nameof(initialEntries));
    }

    public T Entries => Volatile.Read(ref this._entries);

    public void Publish(T newEntries)
    {
        Volatile.Write(ref this._entries, newEntries ?? throw new ArgumentNullException(nameof(newEntries)));
    }
}
