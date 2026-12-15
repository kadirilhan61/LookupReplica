using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

/// <summary>The cache never keeps rows that differ from the database it answers for.</summary>
public sealed class ConsistencyTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task A_save_canceled_after_commit_still_reloads_the_cache()
    {
        await using var database = await FileDatabase.CreateAsync("Türkiye");
        using var cts = new CancellationTokenSource();
        await using var services = await BuildAsync(o => o.UseSqlite(database.ConnectionString).AddInterceptors(new CancelAfterSave(cts)));

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var turkiye = await db.Countries.AsTracking().SingleAsync(c => c.Code == "TR", Ct);
            turkiye.Name = "Renamed";

            // Like a web request aborted by the client right after the database committed.
            await db.SaveChangesAsync(cts.Token);
        }

        Assert.Equal("Renamed", CachedName(services));
    }

    [Fact]
    public async Task An_older_reload_never_overwrites_a_newer_one()
    {
        await using var database = await FileDatabase.CreateAsync("Türkiye");
        var pause = new PauseFirstLoad();
        await using var services = await BuildAsync(o => o.UseSqlite(database.ConnectionString).AddInterceptors(pause));

        // Reload A reads "First", then stalls before storing it; meanwhile "Second" is saved and reloaded.
        pause.Arm();
        var first = RenameAsync(services, "First");
        Assert.True(await pause.Paused.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await RenameAsync(services, "Second");
        pause.Resume();
        await first;

        Assert.Equal("Second", CachedName(services));
    }

    [Fact]
    public async Task Rows_cached_from_one_database_never_answer_a_query_on_another()
    {
        await using var tenantA = await FileDatabase.CreateAsync("Tenant A country");
        await using var tenantB = await FileDatabase.CreateAsync("Tenant B country");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Tenant>();
        services.AddDbContext<TestDbContext>((sp, o) => o
            .UseSqlite(sp.GetRequiredService<Tenant>().ConnectionString ?? tenantA.ConnectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica());
        services.AddLookupReplica<TestDbContext>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<TestDbContext>(Ct);

        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Tenant>().ConnectionString = tenantB.ConnectionString;
        var tenantBContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();

        Assert.Equal("Tenant B country", (await tenantBContext.Countries.SingleAsync(c => c.Code == "TR", Ct)).Name);
        Assert.Equal("Tenant A country", CachedName(provider));
    }

    private static async Task<ServiceProvider> BuildAsync(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestDbContext>(o =>
        {
            configure(o);
            o.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).UseLookupReplica();
        });
        services.AddLookupReplica<TestDbContext>();
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<TestDbContext>(Ct);
        return provider;
    }

    private static async Task RenameAsync(IServiceProvider services, string name)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var turkiye = await db.Countries.AsTracking().SingleAsync(c => c.Code == "TR", Ct);
        turkiye.Name = name;
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The name of TR as the cache holds it.</summary>
    private static string CachedName(IServiceProvider services)
    {
        var cache = services.GetRequiredService<ILookupCacheProvider>();
        var key = LookupCacheKeys.For("lookupreplica", typeof(TestDbContext), typeof(Country).FullName!);
        var snapshot = cache.Get(key) ?? throw new InvalidOperationException("Country is not cached.");
        return ((Country[])snapshot.Items).Single(c => c.Code == "TR").Name;
    }

    private sealed class Tenant
    {
        public string? ConnectionString { get; set; }
    }

    private sealed class CancelAfterSave(CancellationTokenSource cts) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Holds the first table load after arming once it has read its rows, before it stores them.</summary>
    private sealed class PauseFirstLoad : DbCommandInterceptor
    {
        private readonly SemaphoreSlim _resume = new(0);
        private int _armed;

        public SemaphoreSlim Paused { get; } = new(0);

        public void Arm() => _armed = 1;

        public void Resume() => _resume.Release();

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            // The load counts the rows first; pause on the query that reads them.
            if (command.CommandText.Contains("LookupReplica:Load", StringComparison.Ordinal)
                && !command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Paused.Release();
                await _resume.WaitAsync(TimeSpan.FromSeconds(10));
            }

            return result;
        }
    }

    /// <summary>
    /// A SQLite file in WAL mode: a reader keeps its snapshot while a writer commits, as on a server database.
    /// </summary>
    private sealed class FileDatabase : IAsyncDisposable
    {
        private readonly string _path;

        private FileDatabase(string path)
        {
            _path = path;
            ConnectionString = $"Data Source={path};Pooling=False";
        }

        public string ConnectionString { get; }

        public static async Task<FileDatabase> CreateAsync(string turkiyeName)
        {
            var database = new FileDatabase(Path.Combine(Path.GetTempPath(), $"lookupreplica-{Guid.NewGuid():N}.db"));
            await using var seed = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(database.ConnectionString).Options);
            await seed.Database.EnsureCreatedAsync(Ct);
            await seed.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", Ct);
            seed.Regions.Add(new Region { Id = 1, Name = "Europe" });
            seed.Countries.Add(new Country { Id = 1, Code = "TR", Name = turkiyeName, RegionId = 1 });
            await seed.SaveChangesAsync(Ct);
            return database;
        }

        public ValueTask DisposeAsync()
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(_path + suffix);
            }

            return ValueTask.CompletedTask;
        }
    }
}
