using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

/// <summary>LookupReplica also works with the non-relational EF Core InMemory provider.</summary>
public sealed class InMemoryProviderTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public void A_connection_string_built_per_context_is_hashed_once()
    {
        // Each tenant's connection string is often built anew for every context: equal strings must share one identity.
        var unique = Guid.NewGuid().ToString("N");
        string Build() => string.Concat("Data Source=", unique, ";Mode=Memory;Cache=Shared");
        using var first = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(Build()).Options);
        using var second = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(Build()).Options);
        Assert.NotSame(first.Database.GetConnectionString(), second.Database.GetConnectionString());

        var identity = LookupReplica.Internal.DatabaseIdentity.Of(first);

        Assert.True(LookupReplica.Internal.DatabaseIdentity.IsCached(Build()));
        Assert.Equal(identity, LookupReplica.Internal.DatabaseIdentity.Of(second));
    }

    [Fact]
    public async Task InMemory_databases_with_different_names_or_roots_have_their_own_cache()
    {
        var root = new InMemoryDatabaseRoot();
        var otherRoot = new InMemoryDatabaseRoot();
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        await SeedAsync(first, root, "First");
        await SeedAsync(second, root, "Second");
        await SeedAsync(first, otherRoot, "First in another root");

        var services = new ServiceCollection();
        services.AddLookupReplica<TestDbContext>();
        await using var provider = services.BuildServiceProvider();
        var loader = provider.GetRequiredService<LookupTableLoader>();

        TestDbContext Open(string name, InMemoryDatabaseRoot databaseRoot) => new(new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase(name, databaseRoot)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseApplicationServiceProvider(provider)
            .UseLookupReplica()
            .Options);

        foreach (var (name, databaseRoot) in new[] { (first, root), (second, root), (first, otherRoot) })
        {
            await using var context = Open(name, databaseRoot);
            await loader.LoadAllAsync(context, Ct);

            // Change the row behind LookupReplica's back: only the cache still has the loaded value.
            await using var outside = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(name, databaseRoot).Options);
            (await outside.Countries.SingleAsync(Ct)).Name = "Changed outside";
            await outside.SaveChangesAsync(Ct);
        }

        await using var firstDb = Open(first, root);
        await using var secondDb = Open(second, root);
        await using var otherRootDb = Open(first, otherRoot);

        Assert.Equal("First", (await firstDb.Countries.SingleAsync(Ct)).Name);
        Assert.Equal("Second", (await secondDb.Countries.SingleAsync(Ct)).Name);
        Assert.Equal("First in another root", (await otherRootDb.Countries.SingleAsync(Ct)).Name);
    }

    private static async Task SeedAsync(string databaseName, InMemoryDatabaseRoot root, string countryName)
    {
        await using var seed = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(databaseName, root).Options);
        seed.Countries.Add(new Country { Id = 1, Code = "TR", Name = countryName });
        await seed.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Queries_and_SaveChanges_work_with_the_InMemory_provider()
    {
        var root = new InMemoryDatabaseRoot();
        var databaseName = Guid.NewGuid().ToString();
        DbContextOptions<TestDbContext> Plain() => new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(databaseName, root).Options;

        await using (var seed = new TestDbContext(Plain()))
        {
            seed.Countries.Add(new Country { Id = 1, Code = "TR", Name = "Türkiye" });
            await seed.SaveChangesAsync(Ct);
        }

        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o
            .UseInMemoryDatabase(databaseName, root)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica());
        services.AddLookupReplica<TestDbContext>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<TestDbContext>(Ct);

        // Change the row behind LookupReplica's back: only the cache still has the loaded value.
        await using (var outside = new TestDbContext(Plain()))
        {
            (await outside.Countries.SingleAsync(Ct)).Name = "Changed outside";
            await outside.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Equal("Türkiye", (await db.Countries.SingleAsync(c => c.Code == "TR", Ct)).Name);
            Assert.Equal("Changed outside", (await db.Countries.BypassLookupCache().SingleAsync(Ct)).Name);

            db.Countries.Add(new Country { Id = 2, Code = "FR", Name = "France" });
            await db.SaveChangesAsync(Ct);
        }

        // SaveChanges reloaded the table, which also picked up the outside change.
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Equal(new[] { "Changed outside", "France" }, db.Countries.OrderBy(c => c.Id).Select(c => c.Name).ToList());
        }
    }
}
