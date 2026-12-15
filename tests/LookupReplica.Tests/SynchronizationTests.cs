using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Tests;

public sealed class SynchronizationTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task SaveChanges_on_a_lookup_table_reloads_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var writer = host.NewContext();
        writer.Countries.Add(new Country { Code = "DE", Name = "Germany", RegionId = 1 });
        writer.SaveChanges();
        host.Commands.Clear();

        Assert.Equal(4, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task SaveChangesAsync_update_reloads_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var writer = host.NewContext();
        var turkiye = await writer.Countries.AsTracking().FirstAsync(c => c.Code == "TR", Ct);
        turkiye.Name = "Turkiye";
        await writer.SaveChangesAsync(Ct);
        host.Commands.Clear();

        var reloaded = await host.NewContext().Countries.FirstAsync(c => c.Code == "TR", Ct);

        Assert.Equal("Turkiye", reloaded.Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Changes_in_a_transaction_reach_the_cache_only_after_commit()
    {
        await using var host = await TestHost.CreateAsync();
        var writer = host.NewContext();
        await using var transaction = await writer.Database.BeginTransactionAsync(Ct);
        writer.Countries.Add(new Country { Code = "DE", Name = "Germany", RegionId = 1 });
        await writer.SaveChangesAsync(Ct);

        Assert.Equal(3, host.NewContext().Countries.Count());

        await transaction.CommitAsync(Ct);
        host.Commands.Clear();

        Assert.Equal(4, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Rolled_back_changes_never_reach_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var writer = host.NewContext();
        await using (var transaction = await writer.Database.BeginTransactionAsync(Ct))
        {
            writer.Countries.Add(new Country { Code = "DE", Name = "Germany", RegionId = 1 });
            await writer.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        host.Commands.Clear();

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task ExecuteDelete_reloads_the_cache()
    {
        await using var host = await TestHost.CreateAsync();

        var deleted = host.NewContext().Countries.Where(c => c.Code == "FR").ExecuteDelete();
        host.Commands.Clear();

        Assert.Equal(1, deleted);
        Assert.Equal(2, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task ExecuteUpdateAsync_reloads_the_cache()
    {
        await using var host = await TestHost.CreateAsync();

        await host.NewContext().Countries
            .Where(c => c.Code == "JP")
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, "Nippon"), Ct);
        host.Commands.Clear();

        var japan = await host.NewContext().Countries.SingleAsync(c => c.Code == "JP", Ct);
        Assert.Equal("Nippon", japan.Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Saving_other_tables_does_not_reload_lookup_tables()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();
        context.Orders.Add(new Order { CountryId = 2 });

        await context.SaveChangesAsync(Ct);

        Assert.DoesNotContain(host.Commands.Texts, sql => sql.Contains("FROM \"Countries\"", StringComparison.Ordinal));
    }
}
