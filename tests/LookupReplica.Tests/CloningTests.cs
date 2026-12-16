using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

public class WarehouseAddress
{
    public string City { get; set; } = "";

    public string Street { get; set; } = "";
}

public class WarehouseTag
{
    public int Id { get; set; }

    public string Label { get; set; } = "";
}

[LookupTable]
public class Warehouse
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public WarehouseAddress? Address { get; set; }

    public List<WarehouseTag> Tags { get; set; } = [];
}

public class OwnedLookupContext(DbContextOptions<OwnedLookupContext> options) : DbContext(options)
{
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Warehouse>().OwnsOne(w => w.Address);
        modelBuilder.Entity<Warehouse>().OwnsMany(w => w.Tags, tags => tags.HasKey(t => t.Id));
    }
}

public class ShelfPrice
{
    public decimal Amount { get; set; }

    public string Currency { get; set; } = "";
}

[LookupTable]
public class Shelf
{
    public int Id { get; set; }

    public List<string> Labels { get; set; } = [];

    public int[] Sizes { get; set; } = [];

    public byte[] Checksum { get; set; } = [];

    public ShelfPrice Price { get; set; } = new();
}

public class ShelfContext(DbContextOptions<ShelfContext> options) : DbContext(options)
{
    public DbSet<Shelf> Shelves => Set<Shelf>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Shelf>().ComplexProperty(s => s.Price);
}

public sealed class CloningTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task Returned_entities_are_cached_instances_by_default()
    {
        await using var host = await TestHost.CreateAsync();

        var first = host.NewContext().Countries.Single(c => c.Code == "TR");
        var second = host.NewContext().Countries.Single(c => c.Code == "TR");

        Assert.Same(first, second);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Cloning_returns_copies_that_do_not_change_the_cache()
    {
        await using var host = await TestHost.CreateAsync(o => o.CloneReturnedEntities = true);

        var first = host.NewContext().Countries.Single(c => c.Code == "TR");
        first.Name = "Changed";

        var second = host.NewContext().Countries.Single(c => c.Code == "TR");
        Assert.NotSame(first, second);
        Assert.Equal("Türkiye", second.Name);

        var asyncList = await host.NewContext().Countries.Where(c => c.Code == "TR").ToListAsync(Ct);
        Assert.Equal("Türkiye", asyncList[0].Name);

        var projection = host.NewContext().Countries
            .Where(c => c.Code == "TR")
            .Select(c => new { Country = c })
            .Single();
        Assert.NotSame(second, projection.Country);
        projection.Country.Name = "Changed again";
        Assert.Equal("Türkiye", host.NewContext().Countries.Single(c => c.Code == "TR").Name);

        var joined = host.NewContext().Countries
            .Where(c => c.Code == "TR")
            .Join(host.NewContext().Regions, c => c.RegionId, r => r.Id, (c, r) => new { c, r })
            .Single();
        joined.c.Name = "Join changed";
        Assert.Equal("Türkiye", host.NewContext().Countries.Single(c => c.Code == "TR").Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Cloning_copies_owned_objects_and_collections()
    {
        var connectionString = $"Data Source=file:lookupreplica-{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using (var seed = new OwnedLookupContext(new DbContextOptionsBuilder<OwnedLookupContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Warehouses.Add(new Warehouse
            {
                Id = 1,
                Name = "Main",
                Address = new WarehouseAddress { City = "Istanbul", Street = "Istiklal" },
                Tags = [new WarehouseTag { Id = 1, Label = "Cold" }],
            });
            await seed.SaveChangesAsync(Ct);
        }

        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(commands);
        services.AddDbContext<OwnedLookupContext>((sp, o) => o
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
        services.AddLookupReplica<OwnedLookupContext>(o => o.CloneReturnedEntities = true);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<OwnedLookupContext>(Ct);
        commands.Clear();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnedLookupContext>();
            var first = db.Warehouses.Single();
            first.Name = "Changed";
            first.Address!.City = "Ankara";
            first.Tags[0].Label = "Hot";
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OwnedLookupContext>();
            var second = db.Warehouses.Single();
            Assert.Equal("Main", second.Name);
            Assert.Equal("Istanbul", second.Address!.City);
            Assert.Equal("Cold", second.Tags[0].Label);
        }

        Assert.Equal(0, commands.Count);
    }

    [Fact]
    public async Task Cloned_entities_copy_primitive_collections_arrays_and_complex_types()
    {
        var connectionString = $"Data Source=shelves-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using (var seed = new ShelfContext(new DbContextOptionsBuilder<ShelfContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Shelves.Add(new Shelf
            {
                Id = 1,
                Labels = ["a"],
                Sizes = [1, 2],
                Checksum = [7],
                Price = new ShelfPrice { Amount = 10, Currency = "EUR" },
            });
            await seed.SaveChangesAsync(Ct);
        }

        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(commands);
        services.AddDbContext<ShelfContext>((sp, o) => o
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
        services.AddLookupReplica<ShelfContext>(o => o.CloneReturnedEntities = true);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<ShelfContext>(Ct);
        commands.Clear();

        await using (var scope = provider.CreateAsyncScope())
        {
            var first = scope.ServiceProvider.GetRequiredService<ShelfContext>().Shelves.Single();
            first.Labels.Add("changed");
            first.Sizes[0] = 99;
            first.Checksum[0] = 99;
            first.Price.Amount = 99;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var second = scope.ServiceProvider.GetRequiredService<ShelfContext>().Shelves.Single();
            Assert.Equal(["a"], second.Labels);
            Assert.Equal([1, 2], second.Sizes);
            Assert.Equal([7], second.Checksum);
            Assert.Equal(10, second.Price.Amount);
            Assert.Equal("EUR", second.Price.Currency);
        }

        Assert.Equal(0, commands.Count);
    }
}
