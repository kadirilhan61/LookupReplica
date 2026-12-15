using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LookupReplica.WebSample;

/// <summary>Lookup table, marked with the attribute.</summary>
[LookupTable]
public class Country
{
    public int Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public int RegionId { get; set; }

    public Region? Region { get; set; }

    public int CurrencyId { get; set; }
}

/// <summary>Lookup table, marked with the attribute.</summary>
[LookupTable]
public class Region
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

/// <summary>Lookup table, marked with the fluent API.</summary>
public class Currency
{
    public int Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";
}

/// <summary>Marked as a lookup table, but has a global query filter, so LookupReplica does not cache it.</summary>
[LookupTable]
public class Status
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public bool IsActive { get; set; }
}

/// <summary>An ordinary table: always read from the database.</summary>
public class Order
{
    public int Id { get; set; }

    public int CountryId { get; set; }

    public decimal Total { get; set; }
}

public class ShopDbContext(DbContextOptions<ShopDbContext> options) : DbContext(options)
{
    public DbSet<Country> Countries => Set<Country>();

    public DbSet<Region> Regions => Set<Region>();

    public DbSet<Currency> Currencies => Set<Currency>();

    public DbSet<Status> Statuses => Set<Status>();

    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Currency>().IsLookupTable();
        modelBuilder.Entity<Status>().HasQueryFilter(s => s.IsActive);
    }
}

public static class SeedData
{
    public const string DatabaseName = "LookupReplicaWebSample";

    /// <summary>One in-memory database shared by every context in the process.</summary>
    public static InMemoryDatabaseRoot Root { get; } = new();

    /// <summary>A context without LookupReplica, standing in for another service or a SQL script.</summary>
    public static ShopDbContext CreatePlainContext()
        => new(new DbContextOptionsBuilder<ShopDbContext>().UseInMemoryDatabase(DatabaseName, Root).Options);

    public static async Task SeedAsync()
    {
        await using var db = CreatePlainContext();

        db.Regions.AddRange(
            new Region { Id = 1, Name = "Europe" },
            new Region { Id = 2, Name = "Asia" },
            new Region { Id = 3, Name = "Americas" });

        db.Currencies.AddRange(
            new Currency { Id = 1, Code = "TRY", Name = "Turkish lira" },
            new Currency { Id = 2, Code = "EUR", Name = "Euro" },
            new Currency { Id = 3, Code = "JPY", Name = "Japanese yen" });

        db.Countries.AddRange(
            new Country { Id = 1, Code = "TR", Name = "Türkiye", RegionId = 1, CurrencyId = 1 },
            new Country { Id = 2, Code = "FR", Name = "France", RegionId = 1, CurrencyId = 2 },
            new Country { Id = 3, Code = "JP", Name = "Japan", RegionId = 2, CurrencyId = 3 },
            new Country { Id = 4, Code = "DE", Name = "Germany", RegionId = 1, CurrencyId = 2 });

        db.Statuses.AddRange(
            new Status { Id = 1, Name = "Active", IsActive = true },
            new Status { Id = 2, Name = "Archived", IsActive = false });

        db.Orders.AddRange(
            new Order { Id = 1, CountryId = 1, Total = 120m },
            new Order { Id = 2, CountryId = 3, Total = 75m });

        await db.SaveChangesAsync();
    }
}
