using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LookupReplica.Tests;

public sealed class SetupTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task Attribute_and_fluent_marking_are_read_from_the_model()
    {
        await using var host = await TestHost.CreateAsync(load: false);
        var model = host.NewContext().Model;

        Assert.True(model.FindEntityType(typeof(Country))!.IsLookupTable());
        Assert.True(model.FindEntityType(typeof(Region))!.IsLookupTable());
        Assert.True(model.FindEntityType(typeof(Currency))!.IsLookupTable());
        Assert.True(model.FindEntityType(typeof(Status))!.IsLookupTable());
        Assert.False(model.FindEntityType(typeof(Order))!.IsLookupTable());
    }

    [Fact]
    public void Fluent_marking_overrides_the_attribute()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.Entity<Country>().IsLookupTable(false);

        Assert.False(modelBuilder.Model.FindEntityType(typeof(Country))!.IsLookupTable());
    }

    [Fact]
    public async Task The_hosted_service_loads_lookup_tables_at_startup()
    {
        await using var host = await TestHost.CreateAsync(load: false);

        foreach (var service in host.Services.GetServices<IHostedService>())
        {
            await service.StartAsync(Ct);
        }

        host.Commands.Clear();

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task LoadOnStartup_false_registers_no_hosted_service()
    {
        await using var host = await TestHost.CreateAsync(o => o.LoadOnStartup = false, load: false);

        Assert.Empty(host.Services.GetServices<IHostedService>());
    }

    [Fact]
    public async Task Distributed_modes_without_a_distributed_provider_fail_clearly()
    {
        await using var host = await TestHost.CreateAsync(o => o.Mode = LookupCacheMode.Hybrid, load: false);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Loader.LoadAllAsync<TestDbContext>(Ct));

        Assert.Contains("Hybrid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_options_are_rejected()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddLookupReplica<TestDbContext>(o => o.MaxRowCount = 0));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLookupReplica<TestDbContext>(o => o.RefreshInterval = TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLookupReplica<TestDbContext>(o => o.RefreshInterval = TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task The_in_memory_provider_stores_and_removes_snapshots()
    {
        var cache = new InMemoryLookupCacheProvider();
        var snapshot = new LookupSnapshot(typeof(Country), new[] { new Country { Id = 1 } }, DateTimeOffset.UtcNow);

        cache.Set("key", snapshot);
        Assert.Same(snapshot, cache.Get("key"));
        Assert.Same(snapshot, await cache.GetAsync("key", Ct));

        await cache.RemoveAsync("key", Ct);
        Assert.Null(cache.Get("key"));
    }

    [Fact]
    public async Task Cache_keys_include_the_database_identity()
    {
        await using var hostA = await TestHost.CreateAsync(load: false);
        await using var hostB = await TestHost.CreateAsync(load: false);

        var keyA = LookupCacheKeys.For("p", hostA.NewContext(), typeof(Country).FullName!);
        var keyB = LookupCacheKeys.For("p", hostB.NewContext(), typeof(Country).FullName!);

        Assert.NotEqual(keyA, keyB);
        Assert.StartsWith("p:LookupReplica.Tests.TestDbContext:LookupReplica.Tests.Country@", keyA, StringComparison.Ordinal);
        Assert.Equal("p:LookupReplica.Tests.TestDbContext:LookupReplica.Tests.Country@db", LookupCacheKeys.For("p", typeof(TestDbContext), typeof(Country).FullName!, "db"));
        Assert.Equal("p:LookupReplica.Tests.TestDbContext:LookupReplica.Tests.Country", LookupCacheKeys.For("p", typeof(TestDbContext), typeof(Country).FullName!));
    }

    [Fact]
    public void A_snapshot_rejects_rows_of_the_wrong_type()
    {
        Assert.Throws<ArgumentException>(
            () => new LookupSnapshot(typeof(Country), new object[] { new Country() }, DateTimeOffset.UtcNow));
    }
}
