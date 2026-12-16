using LookupReplica.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

[LookupTable]
public class TenantItem
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    public string Name { get; set; } = "";
}

public class TenantFilterContext(DbContextOptions<TenantFilterContext> options) : DbContext(options)
{
    public int TenantId { get; set; }

    public DbSet<TenantItem> Items => Set<TenantItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<TenantItem>().HasQueryFilter(i => i.TenantId == TenantId);
}

/// <summary>
/// Queries on cached rows run through a compiled delegate that queries of the same shape share. These
/// tests check that sharing it never mixes up the values of two queries.
/// </summary>
public sealed class CompiledQueryTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task Queries_of_one_shape_share_a_compiled_delegate_and_keep_their_own_values()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();
        var countryType = db.Model.FindEntityType(typeof(Country))!;
        var rows = await db.Countries.BypassLookupCache().AsNoTracking().ToArrayAsync(Ct);
        var sources = new Dictionary<IEntityType, LookupQuerySource>
        {
            [countryType] = new(rows, typeof(Country), null),
        };

        var turkiye = CompiledLookupQuery.Create(ByCode(db, "TR"), sources)!;
        var france = CompiledLookupQuery.Create(ByCode(db, "FR"), sources)!;

        Assert.Same(turkiye.Delegate, france.Delegate);
        Assert.Equal("Türkiye", Assert.Single((IEnumerable<Country>)turkiye.Run()!).Name);
        Assert.Equal("France", Assert.Single((IEnumerable<Country>)france.Run()!).Name);

        static System.Linq.Expressions.Expression ByCode(TestDbContext db, string code)
            => db.Countries.Where(c => c.Code == code).Expression;
    }

    [Fact]
    public async Task A_captured_variable_is_read_on_every_run()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();

        foreach (var (code, name) in new[] { ("TR", "Türkiye"), ("FR", "France"), ("JP", "Japan"), ("XX", null) })
        {
            Assert.Equal(name, db.Countries.AsNoTracking().FirstOrDefault(c => c.Code == code)?.Name);
            Assert.Equal(name, (await db.Countries.AsNoTracking().FirstOrDefaultAsync(c => c.Code == code, Ct))?.Name);
        }

        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Literal_values_are_not_shared_between_queries()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();

        Assert.Equal("Türkiye", db.Countries.AsNoTracking().Single(c => c.Code == "TR").Name);
        Assert.Equal("France", db.Countries.AsNoTracking().Single(c => c.Code == "FR").Name);
        Assert.Equal(2, db.Countries.Count(c => c.RegionId == 1));
        Assert.Equal(1, db.Countries.Count(c => c.RegionId == 2));
        Assert.Equal(new[] { "FR", "JP" }, db.Countries.OrderBy(c => c.Code).Skip(0).Take(2).Select(c => c.Code).ToList());
        Assert.Equal(new[] { "JP", "TR" }, db.Countries.OrderBy(c => c.Code).Skip(1).Take(2).Select(c => c.Code).ToList());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_shape_compiled_before_a_reload_reads_the_new_rows()
    {
        await using var host = await TestHost.CreateAsync();
        Assert.Equal("Japan", Name(host.NewContext(), "JP"));

        var writer = host.NewContext();
        var japan = await writer.Countries.AsTracking().SingleAsync(c => c.Code == "JP", Ct);
        japan.Name = "Nippon";
        await writer.SaveChangesAsync(Ct);
        host.Commands.Clear();

        Assert.Equal("Nippon", Name(host.NewContext(), "JP"));
        Assert.Equal(0, host.Commands.Count);

        static string Name(TestDbContext db, string code)
            => db.Countries.AsNoTracking().Where(c => c.Code == code).Select(c => c.Name).Single();
    }

    [Fact]
    public async Task Joins_and_grouping_give_the_same_answer_as_the_database()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();

        foreach (var region in new[] { "Europe", "Asia" })
        {
            var fromCache = Query(db.Countries, db.Regions, region);
            var fromDatabase = Query(db.Countries.BypassLookupCache(), db.Regions.BypassLookupCache(), region);
            Assert.Equal(fromDatabase, fromCache);
        }

        var groups = db.Countries
            .GroupBy(c => c.RegionId)
            .Select(g => new { g.Key, Count = g.Count() })
            .OrderBy(g => g.Key)
            .AsEnumerable()
            .Select(g => (g.Key, g.Count))
            .ToList();
        Assert.Equal([((int?)1, 2), ((int?)2, 1)], groups);

        static List<string> Query(IQueryable<Country> countries, IQueryable<Region> regions, string region)
            => (from c in countries
                join r in regions on c.RegionId equals r.Id
                where r.Name == region
                orderby c.Code
                select c.Code + "/" + r.Name).ToList();
    }

    [Fact]
    public async Task Cast_and_OfType_are_answered_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();

        Assert.Equal(3, db.Countries.Cast<Country>().Count());
        Assert.Equal(3, db.Countries.OfType<Country>().Count());
        Assert.Equal(0, host.Commands.Count);

        // They take a non-generic IQueryable; the compiled path maps it to IEnumerable rather than falling back.
        var sources = new Dictionary<IEntityType, LookupQuerySource>
        {
            [db.Model.FindEntityType(typeof(Country))!] = new(Array.Empty<Country>(), typeof(Country), null),
        };
        Assert.NotNull(CompiledLookupQuery.Create(db.Countries.Cast<Country>().Expression, sources));
        Assert.NotNull(CompiledLookupQuery.Create(db.Countries.OfType<Country>().Expression, sources));
    }

    [Fact]
    public async Task A_query_filter_reads_the_values_of_the_context_that_runs_the_query()
    {
        var connectionString = $"Data Source=file:lookupreplica-{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using (var seed = new TenantFilterContext(new DbContextOptionsBuilder<TenantFilterContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Items.AddRange(
                new TenantItem { Id = 1, TenantId = 1, Name = "One" },
                new TenantItem { Id = 2, TenantId = 2, Name = "Two" });
            await seed.SaveChangesAsync(Ct);
        }

        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(commands);
        services.AddDbContext<TenantFilterContext>((sp, o) => o
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
        services.AddLookupReplica<TenantFilterContext>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<TenantFilterContext>(Ct);
        commands.Clear();

        foreach (var tenant in new[] { 1, 2, 1 })
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TenantFilterContext>();
            db.TenantId = tenant;
            Assert.Equal(new[] { tenant }, db.Items.Select(i => i.TenantId).ToList());
        }

        Assert.Equal(0, commands.Count);
    }
}
