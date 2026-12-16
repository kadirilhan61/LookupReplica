using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Tests;

public sealed class QueryInterceptionTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task ToList_on_a_lookup_table_is_served_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();

        var codes = host.NewContext().Countries.OrderBy(c => c.Id).Select(c => c.Code).ToList();

        Assert.Equal(new[] { "TR", "FR", "JP" }, codes);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Where_and_FirstOrDefault_with_a_captured_variable_are_served_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var code = "TR";

        var country = host.NewContext().Countries.Where(c => c.Code == code).FirstOrDefault();

        Assert.Equal("Türkiye", country?.Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("")]
    public async Task String_methods_give_the_database_result_whatever_the_server_culture(string culture)
    {
        await using var host = await TestHost.CreateAsync();
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
        try
        {
            var db = host.NewContext();
            object Run(bool cache)
            {
                var countries = cache ? db.Countries : db.Countries.BypassLookupCache();
                return string.Join(";", new object[]
                {
                    countries.Count(c => c.Name.ToUpper().Contains("I")),
                    countries.Count(c => c.Code.ToLower() == "tr"),
                    countries.Count(c => c.Name.ToLower().StartsWith("t")),
                    countries.Count(c => c.Name.EndsWith("e")),
                    countries.Count(c => string.Compare(c.Code, "G") > 0),
                    countries.Count(c => c.Code.CompareTo("G") < 0),
                    string.Join(",", countries.OrderBy(c => c.Id).Select(c => c.Name.IndexOf("a"))),
                });
            }

            host.Commands.Clear();
            var cached = Run(cache: true);
            Assert.Equal(0, host.Commands.Count);
            Assert.Equal(Run(cache: false), cached);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Async_enumeration_of_cached_rows_honors_WithCancellation()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();
        using var cts = new CancellationTokenSource();
        var read = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var country in context.Countries.OrderBy(c => c.Id).AsAsyncEnumerable().WithCancellation(cts.Token))
            {
                read.Add(country.Code);
                await cts.CancelAsync();
            }
        });

        Assert.Equal(["TR"], read);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Async_operators_are_served_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        var european = await context.Countries.Where(c => c.RegionId == 1).OrderBy(c => c.Code).ToListAsync(Ct);
        var japan = await context.Countries.FirstOrDefaultAsync(c => c.Code == "JP", Ct);
        var count = await context.Countries.CountAsync(Ct);
        var hasEuro = await context.Currencies.AnyAsync(c => c.Code == "EUR", Ct);
        var streamed = new List<string>();
        await foreach (var region in context.Regions.OrderBy(r => r.Name).AsAsyncEnumerable().WithCancellation(Ct))
        {
            streamed.Add(region.Name);
        }

        Assert.Equal(new[] { "FR", "TR" }, european.Select(c => c.Code));
        Assert.Equal("Japan", japan?.Name);
        Assert.Equal(3, count);
        Assert.True(hasEuro);
        Assert.Equal(new[] { "Asia", "Europe" }, streamed);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task First_on_no_match_throws_like_EF_Core()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        Assert.Throws<InvalidOperationException>(() => context.Countries.First(c => c.Code == "XX"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Countries.FirstAsync(c => c.Code == "XX", Ct));
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_join_between_lookup_tables_is_served_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        var asian = (from c in context.Countries
                     join r in context.Regions on c.RegionId equals (int?)r.Id
                     where r.Name == "Asia"
                     select c.Code).ToList();

        Assert.Equal(new[] { "JP" }, asian);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Queries_on_other_tables_go_to_the_database()
    {
        await using var host = await TestHost.CreateAsync();

        var orders = host.NewContext().Orders.ToList();

        Assert.Single(orders);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task Navigation_access_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync();

        var european = host.NewContext().Countries
            .Where(c => c.Region!.Name == "Europe")
            .OrderBy(c => c.Code)
            .Select(c => c.Code)
            .ToList();

        Assert.Equal(new[] { "FR", "TR" }, european);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task Include_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync();

        var turkiye = host.NewContext().Countries.Include(c => c.Region).First(c => c.Code == "TR");

        Assert.Equal("Europe", turkiye.Region?.Name);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task Cached_results_are_not_tracked()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        _ = context.Countries.ToList();

        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task A_tracking_query_that_returns_entities_goes_to_the_database_so_updates_are_saved()
    {
        await using var host = await TestHost.CreateAsync(tracking: QueryTrackingBehavior.TrackAll);
        var context = host.NewContext();

        var turkiye = context.Countries.First(c => c.Code == "TR");
        turkiye.Name = "Edited";
        var saved = context.SaveChanges();
        host.Commands.Clear();

        Assert.Equal(1, saved);
        Assert.Equal("Edited", host.NewContext().Countries.Where(c => c.Code == "TR").Select(c => c.Name).Single());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_tracking_query_that_returns_no_entities_is_served_from_the_cache()
    {
        await using var host = await TestHost.CreateAsync(tracking: QueryTrackingBehavior.TrackAll);
        var context = host.NewContext();

        var count = await context.Countries.CountAsync(Ct);
        var any = context.Countries.Any(c => c.Code == "JP");
        var names = context.Countries.OrderBy(c => c.Id).Select(c => c.Name).ToList();
        var pairs = await context.Countries.OrderBy(c => c.Id).Select(c => new { c.Code, c.Name }).ToListAsync(Ct);
        var noTracking = context.Countries.AsNoTracking().First(c => c.Code == "FR");

        Assert.Equal(3, count);
        Assert.True(any);
        Assert.Equal(new[] { "Türkiye", "France", "Japan" }, names);
        Assert.Equal("TR", pairs[0].Code);
        Assert.Equal("France", noTracking.Name);
        Assert.Equal(0, host.Commands.Count);
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task A_tracking_projection_that_holds_an_entity_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync(tracking: QueryTrackingBehavior.TrackAll);
        var context = host.NewContext();

        var wrapped = context.Countries.Where(c => c.Code == "TR").Select(c => new { Country = c, c.Code }).Single();

        Assert.Equal(EntityState.Unchanged, context.Entry(wrapped.Country).State);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task AsTracking_goes_to_the_database_and_tracks()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        var turkiye = context.Countries.AsTracking().First(c => c.Code == "TR");

        Assert.Equal(EntityState.Unchanged, context.Entry(turkiye).State);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task Global_query_filters_are_applied_to_cached_rows()
    {
        await using var host = await TestHost.CreateAsync();

        var statuses = host.NewContext().Statuses.ToList();

        Assert.Equal("Active", Assert.Single(statuses).Name);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_query_filter_uses_the_current_contexts_values()
    {
        await using var host = await TestHost.CreateAsync();

        var all = host.NewContext();
        all.MinimumStatusId = 0;
        Assert.Equal("Active", Assert.Single(all.Statuses).Name);

        var hidden = host.NewContext();
        hidden.MinimumStatusId = 2;
        Assert.Empty(hidden.Statuses.ToList());
        Assert.Equal(0, await hidden.Statuses.CountAsync(Ct));

        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task IgnoreQueryFilters_returns_every_cached_row()
    {
        await using var host = await TestHost.CreateAsync();
        var context = host.NewContext();

        var names = context.Statuses.IgnoreQueryFilters().OrderBy(s => s.Id).Select(s => s.Name).ToList();

        Assert.Equal(new[] { "Active", "Archived" }, names);
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_save_to_a_filtered_table_reloads_all_rows()
    {
        await using var host = await TestHost.CreateAsync();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var active = await db.Statuses.AsTracking().SingleAsync(s => s.Name == "Active", Ct);
            active.IsActive = false;
            await db.SaveChangesAsync(Ct);
        }

        host.Commands.Clear();
        var context = host.NewContext();
        Assert.Empty(context.Statuses.ToList());
        Assert.Equal(2, context.Statuses.IgnoreQueryFilters().Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task BypassLookupCache_goes_to_the_database()
    {
        await using var host = await TestHost.CreateAsync();

        var count = host.NewContext().Countries.BypassLookupCache().Count();

        Assert.Equal(3, count);
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task Queries_before_the_first_load_go_to_the_database()
    {
        await using var host = await TestHost.CreateAsync(load: false);

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.NotEqual(0, host.Commands.Count);

        await host.Loader.LoadAllAsync<TestDbContext>(Ct);
        host.Commands.Clear();

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_table_over_MaxRowCount_is_not_cached()
    {
        await using var host = await TestHost.CreateAsync(o => o.MaxRowCount = 2);

        Assert.Equal(3, host.NewContext().Countries.Count());
        Assert.NotEqual(0, host.Commands.Count);

        host.Commands.Clear();
        Assert.Equal(2, host.NewContext().Regions.Count());
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_table_that_grows_past_MaxRowCount_while_it_loads_is_not_cached()
    {
        // Rows are added right after the load counted three: the read must notice the fourth and stop.
        var grower = new GrowAfterCount();
        await using var host = await TestHost.CreateAsync(o => o.MaxRowCount = 3, load: false, extraInterceptor: grower);
        grower.ConnectionString = host.ConnectionString;
        await host.Loader.LoadAllAsync<TestDbContext>(Ct);

        host.Commands.Clear();
        Assert.Equal(5, host.NewContext().Countries.Count());
        Assert.NotEqual(0, host.Commands.Count);
    }

    private sealed class GrowAfterCount : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _grown;

        public string? ConnectionString { get; set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            // The load's second command reads the rows; the first one counted them.
            if (ConnectionString is not null
                && command.CommandText.Contains("FROM \"Countries\"", StringComparison.Ordinal)
                && !command.CommandText.Contains("COUNT", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _grown, 1) == 0)
            {
                await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(ConnectionString);
                await connection.OpenAsync(cancellationToken);
                await using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO Countries (Id, Code, Name) VALUES (4, 'DE', 'Germany'), (5, 'IT', 'Italy')";
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }
}
