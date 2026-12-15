using System.Collections.Concurrent;

namespace LookupReplica;

/// <summary>Keeps lookup table snapshots in process memory. Used by <see cref="LookupCacheMode.InMemory"/>.</summary>
public sealed class InMemoryLookupCacheProvider : ILookupCacheProvider
{
    private readonly ConcurrentDictionary<string, LookupSnapshot> _snapshots = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public LookupSnapshot? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _snapshots.TryGetValue(key, out var snapshot) ? snapshot : null;
    }

    /// <inheritdoc />
    public ValueTask<LookupSnapshot?> GetAsync(string key, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Get(key));

    /// <inheritdoc />
    public void Set(string key, LookupSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshots[key] = snapshot;
    }

    /// <inheritdoc />
    public ValueTask SetAsync(string key, LookupSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        Set(key, snapshot);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _snapshots.TryRemove(key, out _);
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        Remove(key);
        return ValueTask.CompletedTask;
    }
}
