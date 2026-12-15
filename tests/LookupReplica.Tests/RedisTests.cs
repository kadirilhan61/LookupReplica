using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace LookupReplica.Tests;

public sealed class RedisFixture : IAsyncLifetime
{
    public IConnectionMultiplexer? Connection { get; private set; }

    public string Configuration { get; private set; } = "";

    public string SkipReason { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable("LOOKUPREPLICA_REDIS") ?? "localhost:6379";
        Configuration = configured;
        try
        {
            var options = ConfigurationOptions.Parse(configured);
            options.AbortOnConnectFail = true;
            options.ConnectTimeout = 2000;
            options.ConnectRetry = 1;
            Connection = await ConnectionMultiplexer.ConnectAsync(options);
        }
        catch (Exception exception)
        {
            SkipReason = $"Redis is not available at {configured}: {exception.Message}";
        }
    }

    public ValueTask DisposeAsync()
    {
        Connection?.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class RedisTests(RedisFixture fixture) : IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => TestHost.Ct;

    private IConnectionMultiplexer Connection
    {
        get
        {
            Assert.SkipUnless(fixture.Connection is not null, fixture.SkipReason);
            return fixture.Connection!;
        }
    }

    private static string NewPrefix() => $"lookupreplica-test-{Guid.NewGuid():N}";

    [Fact]
    public void UseStackExchangeRedis_rejects_InMemory_mode()
    {
        var services = new ServiceCollection();
        var builder = services.AddLookupReplica<TestDbContext>();

        var exception = Assert.Throws<InvalidOperationException>(() => builder.UseStackExchangeRedis("localhost:6379"));

        Assert.Contains(nameof(LookupCacheMode.Distributed), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(LookupCacheMode.Hybrid), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_snapshot_round_trips_through_redis()
    {
        var connection = Connection;
        var prefix = NewPrefix();
        using var provider = new StackExchangeRedisLookupCacheProvider(
            connection,
            new LookupReplicaOptions { Mode = LookupCacheMode.Distributed, KeyPrefix = prefix });
        var loadedAt = DateTimeOffset.UtcNow;
        var snapshot = new LookupSnapshot(
            typeof(Country),
            new[]
            {
                new Country { Id = 7, Code = "NL", Name = "Netherlands", RegionId = 1 },
                new Country { Id = 8, Code = "SE", Name = "Sweden", RegionId = 1 },
            },
            loadedAt,
            source: "database-hash");

        provider.Set(prefix + ":key", snapshot);

        var read = provider.Get(prefix + ":key");
        Assert.NotNull(read);
        Assert.Equal(typeof(Country), read.EntityType);
        Assert.Equal(loadedAt, read.LoadedAt);
        Assert.Equal("database-hash", read.Source);
        var countries = Assert.IsType<Country[]>(read.Items);
        Assert.Equal(new[] { "NL", "SE" }, countries.Select(c => c.Code));
        Assert.Equal("Netherlands", countries[0].Name);
    }

    [Fact]
    public async Task Distributed_mode_answers_queries_from_redis_every_query()
    {
        var connection = Connection;
        var prefix = NewPrefix();
        await using var writer = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Distributed; o.KeyPrefix = prefix; },
            configureBuilder: b => b.UseStackExchangeRedis(connection));

        // A second instance reads the table from Redis without loading it from the database.
        await using var reader = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Distributed; o.KeyPrefix = prefix; },
            load: false,
            connectionString: writer.ConnectionString,
            configureBuilder: b => b.UseStackExchangeRedis(connection));

        var codes = reader.NewContext().Countries.OrderBy(c => c.Id).Select(c => c.Code).ToList();

        Assert.Equal(new[] { "TR", "FR", "JP" }, codes);
        Assert.Equal(0, reader.Commands.Count);

        var writerContext = writer.NewContext();
        writerContext.Countries.Add(new Country { Code = "DE", Name = "Germany", RegionId = 1 });
        await writerContext.SaveChangesAsync(Ct);
        reader.Commands.Clear();

        Assert.Equal(4, reader.NewContext().Countries.Count());
        Assert.Equal(0, reader.Commands.Count);
    }

    [Fact]
    public async Task UseStackExchangeRedis_can_create_and_dispose_its_own_connection()
    {
        if (fixture.Connection is null)
        {
            Assert.Skip(fixture.SkipReason);
        }

        var prefix = NewPrefix();
        await using var host = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Distributed; o.KeyPrefix = prefix; },
            configureBuilder: b => b.UseStackExchangeRedis(fixture.Configuration));

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
        Assert.Equal(3, host.NewContext().Countries.BypassLookupCache().Count());
    }

    [Fact]
    public async Task Hybrid_mode_serves_queries_from_the_local_copy()
    {
        var connection = Connection;
        var prefix = NewPrefix();
        await using var host = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Hybrid; o.KeyPrefix = prefix; },
            configureBuilder: b => b.UseStackExchangeRedis(connection));

        var key = LookupCacheKeys.For(prefix, typeof(TestDbContext), typeof(Country).FullName!);
        await connection.GetDatabase().KeyDeleteAsync(key);

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Hybrid_mode_invalidates_other_instances_over_pub_sub()
    {
        var connection = Connection;
        var prefix = NewPrefix();
        await using var writer = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Hybrid; o.KeyPrefix = prefix; },
            configureBuilder: b => b.UseStackExchangeRedis(connection));
        await using var reader = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Hybrid; o.KeyPrefix = prefix; },
            connectionString: writer.ConnectionString,
            configureBuilder: b => b.UseStackExchangeRedis(connection));

        var readerContext = reader.NewContext();
        Assert.Equal(3, readerContext.Countries.Count());
        Assert.Equal(0, reader.Commands.Count);

        var writerContext = writer.NewContext();
        writerContext.Countries.Add(new Country { Code = "DE", Name = "Germany", RegionId = 1 });
        await writerContext.SaveChangesAsync(Ct);
        reader.Commands.Clear();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        var count = 0;
        while (DateTime.UtcNow < deadline)
        {
            count = readerContext.Countries.Count();
            if (count == 4)
            {
                break;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Equal(4, count);
        Assert.Equal(0, reader.Commands.Count);
    }

    [Fact]
    public async Task Hybrid_mode_invalidates_other_instances_when_a_table_is_removed()
    {
        var connection = Connection;
        var prefix = NewPrefix();
        await using var writer = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Hybrid; o.KeyPrefix = prefix; },
            configureBuilder: b => b.UseStackExchangeRedis(connection));
        await using var reader = await TestHost.CreateAsync(
            o => { o.Mode = LookupCacheMode.Hybrid; o.KeyPrefix = prefix; },
            connectionString: writer.ConnectionString,
            configureBuilder: b => b.UseStackExchangeRedis(connection));

        var readerContext = reader.NewContext();
        Assert.Equal(3, readerContext.Countries.Count());
        Assert.Equal(0, reader.Commands.Count);

        var provider = writer.Services.GetRequiredService<ILookupCacheProvider>();
        await provider.RemoveAsync(LookupCacheKeys.For(prefix, typeof(TestDbContext), typeof(Country).FullName!), Ct);
        reader.Commands.Clear();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        var cacheMissed = false;
        while (DateTime.UtcNow < deadline)
        {
            Assert.Equal(3, readerContext.Countries.Count());
            if (reader.Commands.Count > 0)
            {
                cacheMissed = true;
                break;
            }

            await Task.Delay(25, Ct);
        }

        Assert.True(cacheMissed, "The reader should have dropped its local copy and fallen back to the database.");
    }
}
