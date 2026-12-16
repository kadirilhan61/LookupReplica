using System.Collections.Concurrent;
using System.Reflection;
using StackExchange.Redis;

namespace LookupReplica.Tests;

public class Fee
{
    public Fee(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public string Currency { get; }
}

/// <summary>An entity written in a domain-driven style: no public setters and no parameterless constructor.</summary>
public class DomainCountry
{
    private readonly List<string> _aliases;
    private string _secret;

    public DomainCountry(int id, string code, string secret, Fee fee, params string[] aliases)
    {
        Id = id;
        Code = code;
        _secret = secret;
        Fee = fee;
        _aliases = [.. aliases];
    }

    public int Id { get; private set; }

    public string Code { get; private set; }

    public string Secret => _secret;

    public Fee Fee { get; private set; }

    public IReadOnlyList<string> Aliases => _aliases;

    public string? Note { get; init; }

    public void Rename(string secret) => _secret = secret;
}

/// <summary>A derived type of an inheritance hierarchy, stored in its root's table.</summary>
public class DomainIsland : DomainCountry
{
    public DomainIsland(int id, string code, string ocean)
        : base(id, code, "island", new Fee(1, "EUR"))
    {
        Ocean = ocean;
    }

    public string Ocean { get; private set; }
}

/// <summary>
/// The Redis provider over a fake connection: how snapshots round-trip through Redis, and what happens when
/// Redis rejects a write. The tests in <see cref="RedisTests"/> run the same provider against a real server.
/// </summary>
public sealed class RedisProviderTests
{
    private const string Key = "lookupreplica:test:DomainCountry";

    [Fact]
    public void Rows_round_trip_with_private_state_and_derived_types()
    {
        var redis = new FakeRedis();
        using var writer = Provider(redis, LookupCacheMode.Distributed);
        using var reader = Provider(redis, LookupCacheMode.Distributed);
        var country = new DomainCountry(1, "TR", "secret", new Fee(12.5m, "TRY"), "Turkey", "Türkiye") { Note = "note" };
        var island = new DomainIsland(2, "MT", "Mediterranean");
        var loadedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(3));

        writer.Set(Key, new LookupSnapshot(typeof(DomainCountry), new DomainCountry[] { country, island }, loadedAt, "db"));
        var snapshot = reader.Get(Key);

        Assert.NotNull(snapshot);
        Assert.Equal(typeof(DomainCountry), snapshot.EntityType);
        Assert.Equal(loadedAt, snapshot.LoadedAt);
        Assert.Equal("db", snapshot.Source);
        var rows = (DomainCountry[])snapshot.Items;
        Assert.Equal(1, rows[0].Id);
        Assert.Equal("TR", rows[0].Code);
        Assert.Equal("secret", rows[0].Secret);
        Assert.Equal(12.5m, rows[0].Fee.Amount);
        Assert.Equal("TRY", rows[0].Fee.Currency);
        Assert.Equal(["Turkey", "Türkiye"], rows[0].Aliases);
        Assert.Equal("note", rows[0].Note);
        var restoredIsland = Assert.IsType<DomainIsland>(rows[1]);
        Assert.Equal("MT", restoredIsland.Code);
        Assert.Equal("Mediterranean", restoredIsland.Ocean);
    }

    [Fact]
    public void A_snapshot_written_by_an_older_version_is_treated_as_missing()
    {
        var redis = new FakeRedis();
        redis.Store[Key] = $$"""{"EntityType":"{{typeof(DomainCountry).AssemblyQualifiedName}}","Items":[{"Id":1}]}""";
        using var provider = Provider(redis, LookupCacheMode.Distributed);

        Assert.Null(provider.Get(Key));
    }

    [Theory]
    [InlineData(LookupCacheMode.Distributed)]
    [InlineData(LookupCacheMode.Hybrid)]
    public async Task A_failed_write_never_leaves_the_older_snapshot_in_use(LookupCacheMode mode)
    {
        var redis = new FakeRedis();
        using var provider = Provider(redis, mode);
        provider.Set(Key, Snapshot("OLD"));
        Assert.Equal("OLD", Code(provider.Get(Key)));

        redis.Down = true;
        Assert.ThrowsAny<RedisException>(() => provider.Set(Key, Snapshot("NEW")));
        await Assert.ThrowsAnyAsync<RedisException>(async () => await provider.SetAsync(Key, Snapshot("NEW"), TestHost.Ct));

        // Redis still holds OLD, but this instance knows its write failed: its queries go to the database.
        redis.Down = false;
        Assert.Null(provider.Get(Key));
        Assert.Null(await provider.GetAsync(Key, TestHost.Ct));

        // Once Redis is back, the key is removed so that no instance reads OLD.
        redis.RaiseConnectionRestored();
        Assert.False(redis.Store.ContainsKey(Key));
        Assert.Null(provider.Get(Key));

        provider.Set(Key, Snapshot("NEWER"));
        Assert.Equal("NEWER", Code(provider.Get(Key)));
    }

    [Fact]
    public void A_failed_removal_never_leaves_the_older_snapshot_in_use()
    {
        var redis = new FakeRedis();
        using var provider = Provider(redis, LookupCacheMode.Hybrid);
        provider.Set(Key, Snapshot("OLD"));

        redis.Down = true;
        Assert.ThrowsAny<RedisException>(() => provider.Remove(Key));
        redis.Down = false;

        Assert.Null(provider.Get(Key));
    }

    private static StackExchangeRedisLookupCacheProvider Provider(FakeRedis redis, LookupCacheMode mode)
        => new(redis.Connection, new LookupReplicaOptions { Mode = mode });

    private static LookupSnapshot Snapshot(string code)
        => new(typeof(DomainCountry), new[] { new DomainCountry(1, code, "s", new Fee(1, "EUR")) }, DateTimeOffset.UtcNow);

    private static string? Code(LookupSnapshot? snapshot) => ((DomainCountry[]?)snapshot?.Items)?[0].Code;
}

/// <summary>An in-process stand-in for a Redis server that can be made unavailable.</summary>
public sealed class FakeRedis
{
    private EventHandler<ConnectionFailedEventArgs>? _restored;

    public FakeRedis()
    {
        var database = FakeProxy<IDatabase>.Create(HandleDatabase);
        var subscriber = FakeProxy<ISubscriber>.Create(HandleSubscriber);
        Connection = FakeProxy<IConnectionMultiplexer>.Create((method, args) => method.Name switch
        {
            nameof(IConnectionMultiplexer.GetDatabase) => database,
            nameof(IConnectionMultiplexer.GetSubscriber) => subscriber,
            "add_ConnectionRestored" => Subscribe((EventHandler<ConnectionFailedEventArgs>)args[0]!),
            "remove_ConnectionRestored" => Unsubscribe((EventHandler<ConnectionFailedEventArgs>)args[0]!),
            _ => DefaultOf(method.ReturnType),
        });
    }

    public ConcurrentDictionary<string, string> Store { get; } = new();

    public bool Down { get; set; }

    public IConnectionMultiplexer Connection { get; }

    public void RaiseConnectionRestored() => _restored?.Invoke(this, null!);

    private object? Subscribe(EventHandler<ConnectionFailedEventArgs> handler)
    {
        _restored += handler;
        return null;
    }

    private object? Unsubscribe(EventHandler<ConnectionFailedEventArgs> handler)
    {
        _restored -= handler;
        return null;
    }

    private object? HandleDatabase(MethodInfo method, object?[] args)
    {
        var key = args.Length > 0 && args[0] is RedisKey redisKey ? (string?)redisKey : null;
        return method.Name switch
        {
            nameof(IDatabase.StringGet) => Run(() => Store.TryGetValue(key!, out var value) ? (RedisValue)value : RedisValue.Null),
            nameof(IDatabase.StringGetAsync) => RunAsync(() => Store.TryGetValue(key!, out var value) ? (RedisValue)value : RedisValue.Null),
            nameof(IDatabase.StringSet) => Run(() => { Store[key!] = ((RedisValue)args[1]!).ToString(); return true; }),
            nameof(IDatabase.StringSetAsync) => RunAsync(() => { Store[key!] = ((RedisValue)args[1]!).ToString(); return true; }),
            nameof(IDatabase.KeyDelete) => Run(() => Store.TryRemove(key!, out _)),
            nameof(IDatabase.KeyDeleteAsync) => RunAsync(() => Store.TryRemove(key!, out _)),
            _ => DefaultOf(method.ReturnType),
        };
    }

    private object? HandleSubscriber(MethodInfo method, object?[] args) => method.Name switch
    {
        nameof(ISubscriber.Publish) => Run(() => 0L),
        nameof(ISubscriber.PublishAsync) => RunAsync(() => 0L),
        _ => DefaultOf(method.ReturnType),
    };

    private T Run<T>(Func<T> action)
        => Down ? throw new RedisConnectionException(ConnectionFailureType.SocketFailure, "Redis is down.") : action();

    private Task<T> RunAsync<T>(Func<T> action)
        => Down
            ? Task.FromException<T>(new RedisConnectionException(ConnectionFailureType.SocketFailure, "Redis is down."))
            : Task.FromResult(action());

    private static object? DefaultOf(Type type)
        => type == typeof(void) ? null
            : type == typeof(Task) ? Task.CompletedTask
            : type.IsValueType ? Activator.CreateInstance(type)
            : null;
}

public class FakeProxy<T> : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _handler = null!;

    public static T Create(Func<MethodInfo, object?[], object?> handler)
    {
        var proxy = Create<T, FakeProxy<T>>();
        ((FakeProxy<T>)(object)proxy!)._handler = handler;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!, args ?? []);
}
