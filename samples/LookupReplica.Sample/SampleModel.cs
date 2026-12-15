using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LookupReplica.Sample;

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

/// <summary>Lookup table, marked with the fluent API in <see cref="SampleDbContext.OnModelCreating"/>.</summary>
public class Currency
{
    public int Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";
}

/// <summary>An ordinary table: always read from the database.</summary>
public class Order
{
    public int Id { get; set; }

    public int CountryId { get; set; }

    public Country? Country { get; set; }

    public decimal Total { get; set; }
}

public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    public DbSet<Country> Countries => Set<Country>();

    public DbSet<Region> Regions => Set<Region>();

    public DbSet<Currency> Currencies => Set<Currency>();

    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Currency>().IsLookupTable();
}

public static class SampleData
{
    /// <summary>Options for a context without LookupReplica, standing in for "someone else writing to the database".</summary>
    public static DbContextOptions<SampleDbContext> PlainOptions(InMemoryDatabaseRoot root, string databaseName)
        => new DbContextOptionsBuilder<SampleDbContext>().UseInMemoryDatabase(databaseName, root).Options;

    public static async Task SeedAsync(InMemoryDatabaseRoot root, string databaseName)
    {
        await using var db = new SampleDbContext(PlainOptions(root, databaseName));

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

        db.Orders.AddRange(
            new Order { Id = 1, CountryId = 1, Total = 120m },
            new Order { Id = 2, CountryId = 3, Total = 75m });

        await db.SaveChangesAsync();
    }
}
