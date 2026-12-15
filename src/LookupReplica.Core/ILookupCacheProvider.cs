namespace LookupReplica;

/// <summary>
/// Stores lookup table snapshots. The in-memory provider ships with this package; distributed
/// providers (for example Redis) implement this interface in their own packages.
/// </summary>
/// <remarks>
/// Queries read snapshots synchronously through <see cref="Get"/>, so an implementation should
/// answer it from memory whenever it can.
/// </remarks>
public interface ILookupCacheProvider
{
    /// <summary>Returns the snapshot stored under <paramref name="key"/>, or <see langword="null"/>.</summary>
    /// <param name="key">The cache key of the table.</param>
    LookupSnapshot? Get(string key);

    /// <summary>Returns the snapshot stored under <paramref name="key"/>, or <see langword="null"/>.</summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask<LookupSnapshot?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="snapshot"/> under <paramref name="key"/>, replacing any previous one.</summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="snapshot">The rows of the table.</param>
    void Set(string key, LookupSnapshot snapshot);

    /// <summary>Stores <paramref name="snapshot"/> under <paramref name="key"/>, replacing any previous one.</summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="snapshot">The rows of the table.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask SetAsync(string key, LookupSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>Removes the snapshot stored under <paramref name="key"/>, if any.</summary>
    /// <param name="key">The cache key of the table.</param>
    void Remove(string key);

    /// <summary>Removes the snapshot stored under <paramref name="key"/>, if any.</summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);
}
