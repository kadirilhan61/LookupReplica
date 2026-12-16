using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LookupReplica.Tests;

/// <summary>Changes made outside EF Core reach the cache through periodic refresh.</summary>
public sealed class PeriodicRefreshTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task A_canceled_load_of_every_table_keeps_the_tables_already_cached()
    {
        // The host stopping cancels a periodic refresh: the rows it was replacing are still current.
        await using var host = await TestHost.CreateAsync();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Loader.LoadAllAsync<TestDbContext>(canceled.Token));

        host.Commands.Clear();
        Assert.Equal("Türkiye", host.NewContext().Countries.Single(c => c.Code == "TR").Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Periodic_refresh_picks_up_changes_made_outside_EF_Core()
    {
        await using var host = await TestHost.CreateAsync(
            o =>
            {
                o.LoadOnStartup = false;
                o.RefreshInterval = TimeSpan.FromMilliseconds(50);
            },
            load: true);

        var services = host.Services.GetServices<IHostedService>().ToList();
        var refresh = Assert.Single(services);
        await refresh.StartAsync(Ct);

        try
        {
            await using (var connection = new SqliteConnection(host.ConnectionString))
            {
                await connection.OpenAsync(Ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE Countries SET Name = 'Changed outside' WHERE Code = 'TR'";
                await command.ExecuteNonQueryAsync(Ct);
            }

            var cache = host.Services.GetRequiredService<ILookupCacheProvider>();
            var key = LookupCacheKeys.For("lookupreplica", host.NewContext(), typeof(Country).FullName!);
            var refreshed = false;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = cache.Get(key);
                if (snapshot is not null
                    && ((Country[])snapshot.Items).Any(c => c.Code == "TR" && c.Name == "Changed outside"))
                {
                    refreshed = true;
                    break;
                }

                await Task.Delay(20, Ct);
            }

            Assert.True(refreshed, "The periodic refresh should have reloaded the Country table.");

            await refresh.StopAsync(CancellationToken.None);
            host.Commands.Clear();

            Assert.Equal("Changed outside", host.NewContext().Countries.Single(c => c.Code == "TR").Name);
            Assert.Equal(0, host.Commands.Count);
        }
        finally
        {
            await refresh.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Refresh_interval_registers_the_background_service_even_without_startup_loading()
    {
        await using var host = await TestHost.CreateAsync(
            o =>
            {
                o.LoadOnStartup = false;
                o.RefreshInterval = TimeSpan.FromSeconds(5);
            },
            load: false);

        Assert.Single(host.Services.GetServices<IHostedService>());
    }
}
