using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Tests;

/// <summary>Lookup table marked with the attribute.</summary>
[LookupTable]
public class Country
{
    public int Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public int? RegionId { get; set; }

    public Region? Region { get; set; }
}

/// <summary>Lookup table marked with the fluent API.</summary>
public class Region
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

/// <summary>Lookup table marked with the fluent API.</summary>
public class Currency
{
    public int Id { get; set; }

    public string Code { get; set; } = "";
}

/// <summary>Marked, but has a global query filter, so it is not cached.</summary>
[LookupTable]
public class Status
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public bool IsActive { get; set; }
}

/// <summary>An ordinary table.</summary>
public class Order
{
    public int Id { get; set; }

    public int CountryId { get; set; }

    public Country? Country { get; set; }
}

public class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    /// <summary>Used by the Status query filter to prove the current context's values are applied.</summary>
    public int MinimumStatusId { get; set; }

    public DbSet<Country> Countries => Set<Country>();

    public DbSet<Region> Regions => Set<Region>();

    public DbSet<Currency> Currencies => Set<Currency>();

    public DbSet<Status> Statuses => Set<Status>();

    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Region>().IsLookupTable();
        modelBuilder.Entity<Currency>().IsLookupTable();
        modelBuilder.Entity<Status>().HasQueryFilter(s => s.IsActive && s.Id >= MinimumStatusId);
    }
}
