using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Tests;

/// <summary>
/// A subquery that a lambda captures, such as <c>db.Regions</c> inside <c>Where</c>, is inlined the way EF
/// Core inlines it, so subqueries between lookup tables are answered from the cache.
/// </summary>
public sealed class SubqueryTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task Subqueries_between_lookup_tables_are_answered_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();
        var asia = db.Regions.Where(r => r.Name == "Asia");

        var any = db.Countries.Where(c => db.Regions.Any(r => r.Id == c.RegionId && r.Name == "Asia")).Select(c => c.Code).ToList();
        var pairs = await (from c in db.Countries from r in db.Regions where r.Id == c.RegionId orderby c.Id select c.Code + "/" + r.Name).ToListAsync(Ct);
        var composed = db.Countries.Where(c => asia.Any(r => r.Id == c.RegionId)).Select(c => c.Code).ToList();
        var contains = await db.Countries.Where(c => db.Regions.Where(r => r.Name == "Europe").Select(r => (int?)r.Id).Contains(c.RegionId)).CountAsync(Ct);
        var viaSet = db.Countries.Count(c => db.Set<Region>().Any(r => r.Id == c.RegionId && r.Name == "Europe"));
        var counted = db.Regions.Select(r => new { r.Name, Countries = db.Countries.Count(c => c.RegionId == r.Id) }).OrderBy(r => r.Name).ToList();

        Assert.Equal(0, host.Commands.Count);
        Assert.Equal(["JP"], any);
        Assert.Equal(["TR/Europe", "FR/Europe", "JP/Asia"], pairs);
        Assert.Equal(["JP"], composed);
        Assert.Equal(2, contains);
        Assert.Equal(2, viaSet);
        Assert.Equal([("Asia", 1), ("Europe", 2)], counted.Select(r => (r.Name, r.Countries)));
    }

    [Fact]
    public async Task A_subquery_on_a_table_that_is_not_cached_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();

        var withOrders = db.Countries.Where(c => db.Orders.Any(o => o.CountryId == c.Id)).Select(c => c.Code).ToList();

        Assert.Equal(["TR"], withOrders);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_subquery_of_another_context_is_not_inlined()
    {
        await using var host = await TestHost.CreateAsync();
        var db = host.NewContext();
        var other = host.NewContext();

        // EF Core cannot translate a query that mixes two contexts either; it must not be answered from the cache.
        Assert.ThrowsAny<Exception>(() => db.Countries.Where(c => other.Regions.Any(r => r.Id == c.RegionId)).ToList());
    }

    [Fact]
    public async Task A_tracking_query_with_a_subquery_still_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync(tracking: QueryTrackingBehavior.TrackAll);
        var db = host.NewContext();

        var tracked = db.Countries.Where(c => db.Regions.Any(r => r.Id == c.RegionId && r.Name == "Asia")).ToList();

        Assert.Equal("JP", Assert.Single(tracked).Code);
        Assert.NotEqual(0, host.Commands.Count);
        Assert.Single(db.ChangeTracker.Entries<Country>());
    }
}
