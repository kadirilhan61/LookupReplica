using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    private const string ReleaseLoadLockScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    private readonly IConnectionMultiplexer _connection;
    private readonly IDatabase _database;
    private readonly ISubscriber _subscriber;
    private readonly ILogger<StackExchangeRedisLookupCacheProvider>? _logger;
    private readonly bool _ownsConnection;
    private readonly bool _hybrid;
    private readonly ConcurrentDictionary<string, LookupSnapshot> _local = new(StringComparer.Ordinal);
    private readonly string _channel;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly Action<RedisChannel, RedisValue>? _subscriptionHandler;
    private readonly EventHandler<ConnectionFailedEventArgs>? _connectionRestoredHandler;
    private readonly object _gate = new();
    private bool _disposed;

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

        if (_hybrid)
        {
            _subscriptionHandler = OnInvalidation;
            _connectionRestoredHandler = OnConnectionRestored;
            _connection.ConnectionRestored += _connectionRestoredHandler;
            _subscriber.Subscribe(RedisChannel.Literal(_channel), _subscriptionHandler);
        }
    }

    /// <inheritdoc />
    public LookupSnapshot? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();

        if (_hybrid && _local.TryGetValue(key, out var local))
        {
            return local;
        }

        try
        {
            var value = _database.StringGet(key);
            var snapshot = Deserialize(key, value);
            if (_hybrid && snapshot is not null)
            {
                _local[key] = snapshot;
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

        if (_hybrid && _local.TryGetValue(key, out var local))
        {
            return local;
        }

        try
        {
            var value = await _database.StringGetAsync(key).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Deserialize(key, value);
            if (_hybrid && snapshot is not null)
            {
                _local[key] = snapshot;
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

        var payload = Serialize(snapshot);
        _database.StringSet(key, payload);

        if (_hybrid)
        {
            _local[key] = snapshot;
            PublishInvalidation(key);
        }
    }

    /// <inheritdoc />
    public async ValueTask SetAsync(string key, LookupSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var payload = Serialize(snapshot);
        await _database.StringSetAsync(key, payload).ConfigureAwait(false);

        if (_hybrid)
        {
            _local[key] = snapshot;
            await PublishInvalidationAsync(key).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();

        _database.KeyDelete(key);

        if (_hybrid)
        {
            _local.TryRemove(key, out _);
            PublishInvalidation(key);
        }
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await _database.KeyDeleteAsync(key).ConfigureAwait(false);

        if (_hybrid)
        {
            _local.TryRemove(key, out _);
            await PublishInvalidationAsync(key).ConfigureAwait(false);
        }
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

        if (_hybrid)
        {
            if (_connectionRestoredHandler is not null)
            {
                _connection.ConnectionRestored -= _connectionRestoredHandler;
            }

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

    private static string Serialize(LookupSnapshot snapshot)
    {
        var typeName = snapshot.EntityType.AssemblyQualifiedName
            ?? throw new InvalidOperationException($"Lookup entity type {snapshot.EntityType} has no assembly-qualified name.");

        var payload = new SnapshotPayload
        {
            EntityType = typeName,
            LoadedAt = snapshot.LoadedAt,
            Source = snapshot.Source,
            Items = JsonSerializer.SerializeToElement(snapshot.Items, snapshot.EntityType.MakeArrayType(), SerializerOptions),
        };

        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    private LookupSnapshot? Deserialize(string key, RedisValue value)
    {
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<SnapshotPayload>(value.ToString(), SerializerOptions);
            if (payload is null || string.IsNullOrEmpty(payload.EntityType))
            {
                return null;
            }

            var entityType = Type.GetType(payload.EntityType, throwOnError: false);
            if (entityType is null)
            {
                _logger?.LogWarning(
                    "Could not resolve lookup entity type {EntityType} stored under {Key}; its queries go to the database.",
                    payload.EntityType,
                    key);
                return null;
            }

            var items = JsonSerializer.Deserialize(payload.Items, entityType.MakeArrayType(), SerializerOptions) as Array;
            if (items is null)
            {
                return null;
            }

            return new LookupSnapshot(entityType, items, payload.LoadedAt, payload.Source);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException)
        {
            _logger?.LogWarning(exception, "Could not read lookup table snapshot {Key} from Redis; its queries go to the database.", key);
            return null;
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

        _local.TryRemove(message[(separator + 1)..], out _);
    }

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        // Invalidations published while the connection was down may have been missed.
        _local.Clear();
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

    private sealed class SnapshotPayload
    {
        public string EntityType { get; set; } = "";

        public DateTimeOffset LoadedAt { get; set; }

        public string? Source { get; set; }

        public JsonElement Items { get; set; }
    }
}
