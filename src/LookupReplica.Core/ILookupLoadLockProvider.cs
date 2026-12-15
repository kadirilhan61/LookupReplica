namespace LookupReplica;

/// <summary>
/// Optional interface for a distributed <see cref="ILookupCacheProvider"/> that coordinates loading
/// lookup tables across application instances. When the provider implements it, LookupReplica holds a
/// lock for a table while reading it from the database, so instances starting together do not all
/// run the same query.
/// </summary>
public interface ILookupLoadLockProvider
{
    /// <summary>
    /// Tries to acquire the exclusive load lock for a lookup table. Returns a handle that releases
    /// the lock when disposed, or <see langword="null"/> when another instance currently holds it.
    /// </summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="lease">How long the lock stays valid if its holder crashes without releasing it.</param>
    /// <returns>A handle that releases the lock, or <see langword="null"/>.</returns>
    IDisposable? TryAcquireLoadLock(string key, TimeSpan lease);

    /// <summary>
    /// Tries to acquire the exclusive load lock for a lookup table. Returns a handle that releases
    /// the lock when disposed, or <see langword="null"/> when another instance currently holds it.
    /// </summary>
    /// <param name="key">The cache key of the table.</param>
    /// <param name="lease">How long the lock stays valid if its holder crashes without releasing it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A handle that releases the lock, or <see langword="null"/>.</returns>
    ValueTask<IAsyncDisposable?> TryAcquireLoadLockAsync(string key, TimeSpan lease, CancellationToken cancellationToken = default);
}
