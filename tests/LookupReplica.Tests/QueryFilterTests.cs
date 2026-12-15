using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

public class League
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public bool Active { get; set; }
}

[LookupTable]
public class Team
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public int LeagueId { get; set; }

    public League? League { get; set; }
}

public class NavigationFilterContext(DbContextOptions<NavigationFilterContext> options) : DbContext(options)
{
    public DbSet<League> Leagues => Set<League>();

    public DbSet<Team> Teams => Set<Team>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Team>().HasQueryFilter(t => t.League!.Active);
}

#if NET10_0_OR_GREATER
[LookupTable]
public class NamedItem
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    public bool Active { get; set; }
}

public class NamedFilterContext(DbContextOptions<NamedFilterContext> options) : DbContext(options)
{
    public int TenantId { get; set; } = 1;

    public DbSet<NamedItem> Items => Set<NamedItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NamedItem>().HasQueryFilter("Active", i => i.Active);
        modelBuilder.Entity<NamedItem>().HasQueryFilter("Tenant", i => i.TenantId == TenantId);
    }
}
#endif

public sealed class QueryFilterTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task A_filter_that_needs_the_database_sends_the_query_to_the_database()
    {
        var connectionString = $"Data Source=file:lookupreplica-{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using (var seed = new NavigationFilterContext(new DbContextOptionsBuilder<NavigationFilterContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Leagues.AddRange(new League { Id = 1, Name = "Active", Active = true }, new League { Id = 2, Name = "Old", Active = false });
            seed.Teams.AddRange(
                new Team { Id = 1, Name = "Alpha", LeagueId = 1 },
                new Team { Id = 2, Name = "Beta", LeagueId = 2 });
            await seed.SaveChangesAsync(Ct);
        }

        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(commands);
        services.AddDbContext<NavigationFilterContext>((sp, o) => o
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
        services.AddLookupReplica<NavigationFilterContext>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<NavigationFilterContext>(Ct);
        commands.Clear();

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NavigationFilterContext>();

        Assert.Equal("Alpha", Assert.Single(db.Teams.ToList()).Name);
        Assert.NotEqual(0, commands.Count);

        // Ignoring the filter needs no predicate, so the whole cached table answers.
        commands.Clear();
        Assert.Equal(2, db.Teams.IgnoreQueryFilters().Count());
        Assert.Equal(0, commands.Count);
    }

#if NET10_0_OR_GREATER
    [Fact]
    public async Task Named_query_filters_are_applied_and_can_be_ignored_by_key()
    {
        var connectionString = $"Data Source=file:lookupreplica-{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using (var seed = new NamedFilterContext(new DbContextOptionsBuilder<NamedFilterContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Items.AddRange(
                new NamedItem { Id = 1, TenantId = 1, Active = true },
                new NamedItem { Id = 2, TenantId = 1, Active = false },
                new NamedItem { Id = 3, TenantId = 2, Active = true });
            await seed.SaveChangesAsync(Ct);
        }

        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(commands);
        services.AddDbContext<NamedFilterContext>((sp, o) => o
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
        services.AddLookupReplica<NamedFilterContext>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<NamedFilterContext>(Ct);
        commands.Clear();

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NamedFilterContext>();
        db.TenantId = 1;

        Assert.Equal(new[] { 1 }, db.Items.Select(i => i.Id).ToList());
        Assert.Equal(new[] { 1, 2 }, db.Items.IgnoreQueryFilters(["Active"]).OrderBy(i => i.Id).Select(i => i.Id).ToList());
        Assert.Equal(new[] { 1, 2, 3 }, db.Items.IgnoreQueryFilters().OrderBy(i => i.Id).Select(i => i.Id).ToList());
        Assert.Equal(0, commands.Count);

        db.TenantId = 2;
        Assert.Equal(new[] { 3 }, db.Items.Select(i => i.Id).ToList());
        Assert.Equal(0, commands.Count);
    }
#endif
}
