using System.Collections.Concurrent;
using LookupReplica.Internal;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace LookupReplica;

/// <summary>
/// Stores lookup table snapshots in Redis. In <see cref="LookupCacheMode.Distributed"/> mode every
/// read goes to Redis; in <see cref="LookupCacheMode.Hybrid"/> mode an in-memory copy is kept per
/// instance and invalidated over Redis pub/sub when the shared copy changes.
/// </summary>
public sealed class StackExchangeRedisLookupCacheProvider : ILookupCacheProvider, ILookupLoadLockProvider, IDisposable
{
    /// <summary>How long to wait between attempts to remove a key whose write to Redis failed.</summary>
    private static readonly long RepairIntervalMilliseconds = (long)TimeSpan.FromSeconds(5).TotalMilliseconds;

    private const string ReleaseLoadLockScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    private readonly IConnectionMultiplexer _connection;
    private readonly IDatabase _database;
    private readonly ISubscriber _subscriber;
    private readonly ILogger<StackExchangeRedisLookupCacheProvider>? _logger;
    private readonly bool _ownsConnection;
    private readonly bool _hybrid;
    private readonly ConcurrentDictionary<string, LookupSnapshot> _local = new(StringComparer.Ordinal);

    // Keys whose last write or removal failed: Redis may still hold an older snapshot under them, so this
    // instance answers their queries from the database until the key is removed from Redis or written again.
    private readonly ConcurrentDictionary<string, UnsyncedKey> _unsynced = new(StringComparer.Ordinal);
    private readonly string _channel;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly Action<RedisChannel, RedisValue>? _subscriptionHandler;
    private readonly EventHandler<ConnectionFailedEventArgs>? _connectionRestoredHandler;
    private readonly object _gate = new();
    private bool _disposed;

    // Changes whenever local copies are dropped, so that a snapshot read from Redis before an invalidation
    // arrived is never kept as the local copy afterwards.
    private long _localGeneration;

    // Local copies are used only while the invalidation channel is subscribed: without it, a change saved
    // by another instance would go unnoticed.
    private volatile bool _subscribed;

    /// <summary>Creates a provider over an existing Redis connection. The connection is not disposed with the provider.</summary>
    /// <param name="connection">The Redis connection.</param>
    /// <param name="options">The LookupReplica options. <see cref="LookupReplicaOptions.Mode"/> must be Distributed or Hybrid.</param>
    /// <param name="logger">The logger.</param>
    public StackExchangeRedisLookupCacheProvider(
        IConnectionMultiplexer connection,
        LookupReplicaOptions options,
        ILogger<StackExchangeRedisLookupCacheProvider>? logger = null)
        : this(connection, options, logger, ownsConnection: false)
    {
    }

    internal StackExchangeRedisLookupCacheProvider(
        IConnectionMultiplexer connection,
        LookupReplicaOptions options,
        ILogger<StackExchangeRedisLookupCacheProvider>? logger,
        bool ownsConnection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Mode is not (LookupCacheMode.Distributed or LookupCacheMode.Hybrid))
        {
            throw new InvalidOperationException(
                $"The Redis cache provider requires {nameof(LookupCacheMode)}.{nameof(LookupCacheMode.Distributed)} or " +
                $"{nameof(LookupCacheMode)}.{nameof(LookupCacheMode.Hybrid)}, but the mode is {options.Mode}.");
        }

        _connection = connection;
        _database = connection.GetDatabase();
        _subscriber = connection.GetSubscriber();
        _logger = logger;
        _ownsConnection = ownsConnection;
        _hybrid = options.Mode == LookupCacheMode.Hybrid;
        _channel = $"{options.KeyPrefix}:invalidation";

        _connectionRestoredHandler = OnConnectionRestored;
        _connection.ConnectionRestored += _connectionRestoredHandler;
        if (_hybrid)
        {
            _subscriptionHandler = OnInvalidation;
            try
            {
                _subscriber.Subscribe(RedisChannel.Literal(_channel), _subscriptionHandler);
                _subscribed = true;
            }
            catch (Exception exception) when (IsRedisUnavailable(exception))
            {
                _logger?.LogWarning(
                    exception,
                    "Could not subscribe to {Channel}; lookup tables are read from Redis on every query until the connection is restored.",
                    _channel);
            }
        }
    }

    /// <inheritdoc />
    public LookupSnapshot? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();

        if (IsUnsynced(key))
        {
            return null;
        }

        if (_hybrid && _subscribed && _local.TryGetValue(key, out var local))
        {
            return local;
        }

        var generation = Interlocked.Read(ref _localGeneration);

        try
        {
            var value = _database.StringGet(key);
            var snapshot = Deserialize(key, value);
            if (snapshot is not null)
            {
                KeepLocal(key, snapshot, generation);
            }

            return snapshot;
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            _logger?.LogWarning(exception, "Redis is unavailable while reading lookup table {Key}; its queries go to the database.", key);
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask<LookupSnapshot?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (IsUnsynced(key))
        {
            return null;
        }

        if (_hybrid && _subscribed && _local.TryGetValue(key, out var local))
        {
            return local;
        }

        var generation = Interlocked.Read(ref _localGeneration);

        try
        {
            var value = await _database.StringGetAsync(key).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Deserialize(key, value);
            if (snapshot is not null)
            {
                KeepLocal(key, snapshot, generation);
            }

            return snapshot;
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            _logger?.LogWarning(exception, "Redis is unavailable while reading lookup table {Key}; its queries go to the database.", key);
            return null;
        }
    }

    /// <inheritdoc />
    public void Set(string key, LookupSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ThrowIfDisposed();

        var payload = LookupSnapshotSerializer.Serialize(snapshot);
        var generation = InvalidateLocal(key);
        try
        {
            _database.StringSet(key, payload);
            if (_hybrid)
            {
                PublishInvalidation(key);
            }
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            MarkUnsynced(key);
            throw;
        }

        _unsynced.TryRemove(key, out _);
        KeepLocal(key, snapshot, generation);
    }

    /// <inheritdoc />
    public async ValueTask SetAsync(string key, LookupSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var payload = LookupSnapshotSerializer.Serialize(snapshot);
        var generation = InvalidateLocal(key);
        try
        {
            await _database.StringSetAsync(key, payload).ConfigureAwait(false);
            if (_hybrid)
            {
                await PublishInvalidationAsync(key).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            MarkUnsynced(key);
            throw;
        }

        _unsynced.TryRemove(key, out _);
        KeepLocal(key, snapshot, generation);
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();

        InvalidateLocal(key);
        try
        {
            _database.KeyDelete(key);
            if (_hybrid)
            {
                PublishInvalidation(key);
            }
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            MarkUnsynced(key);
            throw;
        }

        _unsynced.TryRemove(key, out _);
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        InvalidateLocal(key);
        try
        {
            await _database.KeyDeleteAsync(key).ConfigureAwait(false);
            if (_hybrid)
            {
                await PublishInvalidationAsync(key).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsRedisUnavailable(exception))
        {
            MarkUnsynced(key);
            throw;
        }

        _unsynced.TryRemove(key, out _);
    }

    /// <inheritdoc />
    public IDisposable? TryAcquireLoadLock(string key, TimeSpan lease)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateLoadLockLease(lease);
        ThrowIfDisposed();

        var lockKey = LoadLockKey(key);
        var token = Guid.NewGuid().ToString("N");
        return _database.StringSet(lockKey, token, lease, When.NotExists)
            ? new RedisLoadLock(this, lockKey, token)
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable?> TryAcquireLoadLockAsync(
        string key,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateLoadLockLease(lease);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var lockKey = LoadLockKey(key);
        var token = Guid.NewGuid().ToString("N");
        var acquired = await _database.StringSetAsync(lockKey, token, lease, When.NotExists).ConfigureAwait(false);
        return acquired ? new RedisLoadLock(this, lockKey, token) : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (_connectionRestoredHandler is not null)
        {
            _connection.ConnectionRestored -= _connectionRestoredHandler;
        }

        if (_hybrid)
        {
            if (_subscriptionHandler is not null)
            {
                try
                {
                    _subscriber.Unsubscribe(RedisChannel.Literal(_channel), _subscriptionHandler);
                }
                catch (Exception exception) when (IsRedisUnavailable(exception))
                {
                    _logger?.LogDebug(exception, "Could not unsubscribe from {Channel} while disposing the Redis provider.", _channel);
                }
            }
        }

        if (_ownsConnection)
        {
            _connection.Dispose();
        }
    }

    private LookupSnapshot? Deserialize(string key, RedisValue value)
    {
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        var snapshot = LookupSnapshotSerializer.Deserialize(value.ToString(), out var problem);
        if (snapshot is null)
        {
            _logger?.LogWarning(
                "Could not read lookup table snapshot {Key} from Redis ({Problem}); its queries go to the database.",
                key,
                problem);
        }

        return snapshot;
    }

    /// <summary>Drops the local copy of <paramref name="key"/> and returns the generation that follows.</summary>
    private long InvalidateLocal(string key)
    {
        var generation = Interlocked.Increment(ref _localGeneration);
        _local.TryRemove(key, out _);
        return generation;
    }

    /// <summary>
    /// Keeps <paramref name="snapshot"/> as the local copy in Hybrid mode, unless local copies were dropped
    /// since <paramref name="generation"/>: an invalidation that arrived meanwhile may be about a newer snapshot.
    /// </summary>
    private void KeepLocal(string key, LookupSnapshot snapshot, long generation)
    {
        if (!_hybrid || !_subscribed || Interlocked.Read(ref _localGeneration) != generation)
        {
            return;
        }

        _local[key] = snapshot;

        // An invalidation between the check and the store found nothing to remove: undo the store.
        if (Interlocked.Read(ref _localGeneration) != generation)
        {
            _local.TryRemove(new KeyValuePair<string, LookupSnapshot>(key, snapshot));
        }
    }

    private async Task SubscribeAsync()
    {
        try
        {
            await _subscriber.SubscribeAsync(RedisChannel.Literal(_channel), _subscriptionHandler!).ConfigureAwait(false);
            Interlocked.Increment(ref _localGeneration);
            _local.Clear();
            _subscribed = true;
        }
        catch (Exception exception) when (IsRedisUnavailable(exception) || exception is ObjectDisposedException)
        {
            _logger?.LogDebug(exception, "Could not subscribe to {Channel} yet; will try again when the connection is restored.", _channel);
        }
    }

    /// <summary>
    /// Whether the last write of <paramref name="key"/> failed. Starts an attempt to remove the key from
    /// Redis, at most once per interval, so that no instance keeps reading the older snapshot.
    /// </summary>
    private bool IsUnsynced(string key)
    {
        if (!_unsynced.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (entry.TryClaimRepair())
        {
            _ = RepairAsync(key, entry);
        }

        return true;
    }

    private void MarkUnsynced(string key)
    {
        InvalidateLocal(key);
        _unsynced[key] = new UnsyncedKey(RepairIntervalMilliseconds);
        _logger?.LogWarning(
            "Could not write lookup table {Key} to Redis; this instance sends its queries to the database until the key is removed or written again.",
            key);
    }

    /// <summary>
    /// Removes a key whose write failed, so that every instance stops reading the older snapshot it may
    /// still hold. If a newer write succeeded meanwhile it is removed too: its queries then go to the
    /// database until the next load, which is slower but never wrong.
    /// </summary>
    private async Task RepairAsync(string key, UnsyncedKey entry)
    {
        try
        {
            await _database.KeyDeleteAsync(key).ConfigureAwait(false);
            if (_hybrid)
            {
                await PublishInvalidationAsync(key).ConfigureAwait(false);
            }

            if (_unsynced.TryRemove(new KeyValuePair<string, UnsyncedKey>(key, entry)))
            {
                _logger?.LogWarning(
                    "Removed lookup table {Key} from Redis after a failed write; its queries go to the database until it is loaded again.",
                    key);
            }
        }
        catch (Exception exception) when (IsRedisUnavailable(exception) || exception is ObjectDisposedException)
        {
            _logger?.LogDebug(exception, "Could not remove lookup table {Key} from Redis yet; will try again.", key);
        }
    }

    private void PublishInvalidation(string key)
    {
        _subscriber.Publish(RedisChannel.Literal(_channel), InvalidationMessage(key));
    }

    private Task PublishInvalidationAsync(string key)
        => _subscriber.PublishAsync(RedisChannel.Literal(_channel), InvalidationMessage(key));

    private string InvalidationMessage(string key) => $"{_instanceId}|{key}";

    private void OnInvalidation(RedisChannel channel, RedisValue value)
    {
        var message = value.ToString();
        if (message.StartsWith(_instanceId + "|", StringComparison.Ordinal))
        {
            return;
        }

        var separator = message.IndexOf('|');
        if (separator < 0)
        {
            return;
        }

        InvalidateLocal(message[(separator + 1)..]);
    }

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        // Invalidations published while the connection was down may have been missed.
        Interlocked.Increment(ref _localGeneration);
        _local.Clear();
        if (_hybrid && !_subscribed)
        {
            _ = SubscribeAsync();
        }

        foreach (var (key, entry) in _unsynced)
        {
            _ = RepairAsync(key, entry);
        }
    }

    private static string LoadLockKey(string key) => $"{key}:load-lock";

    private static void ValidateLoadLockLease(TimeSpan lease)
    {
        if (lease <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "The lock lease must be greater than zero.");
        }
    }

    private void ReleaseLoadLock(string lockKey, string token)
    {
        try
        {
            _database.ScriptEvaluate(ReleaseLoadLockScript, [lockKey], [token]);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or ObjectDisposedException)
        {
            _logger?.LogDebug(exception, "Could not release the load lock {LockKey} in Redis.", lockKey);
        }
    }

    private async Task ReleaseLoadLockAsync(string lockKey, string token)
    {
        try
        {
            await _database.ScriptEvaluateAsync(ReleaseLoadLockScript, [lockKey], [token]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or ObjectDisposedException)
        {
            _logger?.LogDebug(exception, "Could not release the load lock {LockKey} in Redis.", lockKey);
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private static bool IsRedisUnavailable(Exception exception)
        => exception is RedisException or TimeoutException;

    private sealed class RedisLoadLock(StackExchangeRedisLookupCacheProvider provider, string lockKey, string token)
        : IDisposable, IAsyncDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                provider.ReleaseLoadLock(lockKey, token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await provider.ReleaseLoadLockAsync(lockKey, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A key whose write failed, and when the next attempt to remove it from Redis is due.</summary>
    private sealed class UnsyncedKey(long intervalMilliseconds)
    {
        private long _nextRepair = Environment.TickCount64 + intervalMilliseconds;

        /// <summary>Returns <see langword="true"/> to one caller once the next attempt is due.</summary>
        public bool TryClaimRepair()
        {
            var due = Interlocked.Read(ref _nextRepair);
            var now = Environment.TickCount64;
            return now >= due && Interlocked.CompareExchange(ref _nextRepair, now + intervalMilliseconds, due) == due;
        }
    }
}
