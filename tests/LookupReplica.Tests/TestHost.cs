using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

/// <summary>
/// A service provider wired like an application: AddDbContext with UseLookupReplica, AddLookupReplica,
/// and a command recorder that shows whether a query reached the database.
/// Each host owns its own shared in-memory SQLite database.
/// </summary>
public sealed class TestHost : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly ServiceProvider _services;
    private readonly List<AsyncServiceScope> _scopes = [];

    private TestHost(SqliteConnection keepAlive, ServiceProvider services, string connectionString)
    {
        _keepAlive = keepAlive;
        _services = services;
        ConnectionString = connectionString;
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public string ConnectionString { get; }

    public IServiceProvider Services => _services;

    public CommandRecorder Commands => _services.GetRequiredService<CommandRecorder>();

    public LookupTableLoader Loader => _services.GetRequiredService<LookupTableLoader>();

    /// <param name="configure">Configures LookupReplica.</param>
    /// <param name="load">Loads the lookup tables before returning.</param>
    /// <param name="tracking">The context's default tracking: NoTracking, as recommended for LookupReplica.</param>
    /// <param name="connectionString">An existing shared SQLite connection string; when omitted a new seeded database is created.</param>
    /// <param name="configureBuilder">Configures the builder returned by AddLookupReplica, for example to register Redis.</param>
    /// <param name="extraInterceptor">An additional command interceptor, for example to slow database reads in a test.</param>
    public static async Task<TestHost> CreateAsync(
        Action<LookupReplicaOptions>? configure = null,
        bool load = true,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking,
        string? connectionString = null,
        Action<LookupReplicaBuilder>? configureBuilder = null,
        DbCommandInterceptor? extraInterceptor = null)
    {
        var seedDatabase = connectionString is null;
        connectionString ??= $"Data Source=file:lookupreplica-{Guid.NewGuid():N}?mode=memory&cache=shared";
        var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);

        if (seedDatabase)
        {
            // Seed through a plain context so that seeding does not fill the cache.
            await using var seed = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connectionString).Options);
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Regions.AddRange(new Region { Id = 1, Name = "Europe" }, new Region { Id = 2, Name = "Asia" });
            seed.Countries.AddRange(
                new Country { Id = 1, Code = "TR", Name = "Türkiye", RegionId = 1 },
                new Country { Id = 2, Code = "FR", Name = "France", RegionId = 1 },
                new Country { Id = 3, Code = "JP", Name = "Japan", RegionId = 2 });
            seed.Currencies.AddRange(new Currency { Id = 1, Code = "TRY" }, new Currency { Id = 2, Code = "EUR" });
            seed.Statuses.AddRange(
                new Status { Id = 1, Name = "Active", IsActive = true },
                new Status { Id = 2, Name = "Archived", IsActive = false });
            seed.Orders.Add(new Order { Id = 1, CountryId = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<CommandRecorder>();
        services.AddDbContext<TestDbContext>((sp, options) =>
        {
            options
                .UseSqlite(connectionString)
                .UseQueryTrackingBehavior(tracking)
                .UseLookupReplica()
                .AddInterceptors(sp.GetRequiredService<CommandRecorder>());

            if (extraInterceptor is not null)
            {
                options.AddInterceptors(extraInterceptor);
            }
        });
        var lookupBuilder = services.AddLookupReplica<TestDbContext>(configure);
        configureBuilder?.Invoke(lookupBuilder);

        var host = new TestHost(keepAlive, services.BuildServiceProvider(validateScopes: true), connectionString);
        if (load)
        {
            await host.Loader.LoadAllAsync<TestDbContext>(Ct);
        }

        host.Commands.Clear();
        return host;
    }

    /// <summary>A context from a new scope, like one per web request.</summary>
    public TestDbContext NewContext()
    {
        var scope = _services.CreateAsyncScope();
        _scopes.Add(scope);
        return scope.ServiceProvider.GetRequiredService<TestDbContext>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var scope in _scopes)
        {
            await scope.DisposeAsync();
        }

        await _services.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }
}

/// <summary>Records every SQL command sent to the database.</summary>
public sealed class CommandRecorder : DbCommandInterceptor
{
    private readonly ConcurrentQueue<string> _texts = new();

    public int Count => _texts.Count;

    public IReadOnlyCollection<string> Texts => _texts.ToArray();

    public void Clear() => _texts.Clear();

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        _texts.Enqueue(command.CommandText);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        _texts.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        _texts.Enqueue(command.CommandText);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        _texts.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        _texts.Enqueue(command.CommandText);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        _texts.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
