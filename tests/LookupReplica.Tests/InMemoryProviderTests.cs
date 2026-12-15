using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

/// <summary>LookupReplica also works with the non-relational EF Core InMemory provider.</summary>
public sealed class InMemoryProviderTests
{
    private static CancellationToken Ct => TestHost.Ct;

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
