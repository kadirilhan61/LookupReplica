using System.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

[LookupTable]
public class Tag
{
    public int Id { get; set; }

    public string? Note { get; set; }

    public int? Score { get; set; }

    public int? GroupId { get; set; }
}

[LookupTable]
public class TagGroup
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

public class TagContext(DbContextOptions<TagContext> options) : DbContext(options)
{
    public DbSet<Tag> Tags => Set<Tag>();

    public DbSet<TagGroup> Groups => Set<TagGroup>();
}

/// <summary>
/// A host over a lookup table with null values. SQLite does not take part in ambient transactions, so EF
/// Core's warning about them is ignored: the tests use a <see cref="CommittableTransaction"/> only to see
/// when LookupReplica reloads.
/// </summary>
public sealed class TagHost : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly ServiceProvider _services;

    private TagHost(SqliteConnection keepAlive, ServiceProvider services)
    {
        _keepAlive = keepAlive;
        _services = services;
    }

    public IServiceProvider Services => _services;

    public CommandRecorder Commands => _services.GetRequiredService<CommandRecorder>();

    public static async Task<TagHost> CreateAsync()
    {
        var connectionString = $"Data Source=file:lookupreplica-tags-{Guid.NewGuid():N}?mode=memory&cache=shared";
        var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(TestHost.Ct);
        await using (var seed = new TagContext(new DbContextOptionsBuilder<TagContext>().UseSqlite(connectionString).Options))
        {
            await seed.Database.EnsureCreatedAsync(TestHost.Ct);
            seed.Groups.Add(new TagGroup { Id = 1, Name = "Group" });
            seed.Tags.AddRange(
                new Tag { Id = 1, Note = "x1", Score = 2, GroupId = 1 },
                new Tag { Id = 2, Note = null, Score = null, GroupId = null });
            await seed.SaveChangesAsync(TestHost.Ct);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<CommandRecorder>();
        services.AddDbContext<TagContext>((sp, options) => options
            .UseSqlite(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseLookupReplica()
            .AddInterceptors(sp.GetRequiredService<CommandRecorder>())
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.AmbientTransactionWarning)));
        services.AddLookupReplica<TagContext>();

        var host = new TagHost(keepAlive, services.BuildServiceProvider(validateScopes: true));
        await host.Services.GetRequiredService<LookupTableLoader>().LoadAllAsync<TagContext>(TestHost.Ct);
        host.Commands.Clear();
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }
}

/// <summary>
/// SQL propagates nulls where LINQ to Objects throws. A query that meets a null value in memory is answered
/// by the database, so its result is the one the database gives, never an exception the database would not throw.
/// </summary>
public sealed class NullSemanticsTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task A_method_called_on_a_null_string_is_answered_by_the_database()
    {
        await using var host = await TagHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TagContext>();

        Assert.Equal(1, db.Tags.Count(t => t.Note!.Contains("x")));
        Assert.Equal(1, await db.Tags.CountAsync(t => t.Note!.Contains("x"), Ct));
        Assert.Equal([1], db.Tags.Where(t => t.Note!.StartsWith("x")).Select(t => t.Id).ToList());
        Assert.Equal([1], await db.Tags.Where(t => t.Note!.StartsWith("x")).Select(t => t.Id).ToListAsync(Ct));
        Assert.Equal(1, (await db.Tags.FirstOrDefaultAsync(t => t.Note!.EndsWith("1"), Ct))?.Id);
        Assert.Equal(new string?[] { "X1", null }, db.Tags.OrderBy(t => t.Id).Select(t => t.Note!.ToUpper()).ToList());

        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_query_that_reads_no_null_value_stays_in_the_cache()
    {
        await using var host = await TagHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TagContext>();

        Assert.Equal(1, db.Tags.Count(t => t.Note != null && t.Note.Contains("x")));
        Assert.Equal([1], await db.Tags.Where(t => t.Note == "x1").Select(t => t.Id).ToListAsync(Ct));

        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task Reading_the_value_of_a_null_nullable_is_answered_by_the_database()
    {
        await using var host = await TagHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TagContext>();

        Assert.Equal(1, db.Tags.Count(t => t.Score!.Value > 1));
        Assert.Equal(1, await db.Tags.CountAsync(t => t.Score!.Value > 1, Ct));
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_left_join_that_reads_a_missing_row_is_answered_by_the_database()
    {
        await using var host = await TagHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TagContext>();

        var rows = await (
            from t in db.Tags
            join g in db.Groups on t.GroupId equals g.Id into groups
            from g in groups.DefaultIfEmpty()
            orderby t.Id
            select new { t.Id, Group = g!.Name }).ToListAsync(Ct);

        Assert.Equal([(1, (string?)"Group"), (2, null)], rows.Select(r => (r.Id, (string?)r.Group)));
        Assert.NotEqual(0, host.Commands.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_TransactionScope_reloads_the_cache_when_it_commits_even_after_the_context_was_disposed(bool disposeContextFirst)
    {
        await using var host = await TagHost.CreateAsync();

        using (var transaction = new CommittableTransaction())
        {
            var scope = host.Services.CreateScope();
            Transaction.Current = transaction;
            try
            {
                var db = scope.ServiceProvider.GetRequiredService<TagContext>();
                db.Tags.Add(new Tag { Id = 3, Note = "x3" });
                db.SaveChanges();
            }
            finally
            {
                Transaction.Current = null;
            }

            if (disposeContextFirst)
            {
                scope.Dispose();
            }

            transaction.Commit();
            scope.Dispose();
        }

        using var check = host.Services.CreateScope();
        var reader = check.ServiceProvider.GetRequiredService<TagContext>();
        host.Commands.Clear();
        Assert.Equal(3, await reader.Tags.CountAsync(Ct));
        Assert.Equal(0, host.Commands.Count);
    }

    [Fact]
    public async Task A_TransactionScope_that_rolls_back_does_not_reload_the_cache()
    {
        await using var host = await TagHost.CreateAsync();

        using (var transaction = new CommittableTransaction())
        {
            using var scope = host.Services.CreateScope();
            Transaction.Current = transaction;
            try
            {
                var db = scope.ServiceProvider.GetRequiredService<TagContext>();
                db.Tags.Add(new Tag { Id = 3, Note = "x3" });
                db.SaveChanges();
            }
            finally
            {
                Transaction.Current = null;
            }

            transaction.Rollback();
        }

        using var check = host.Services.CreateScope();
        var reader = check.ServiceProvider.GetRequiredService<TagContext>();
        host.Commands.Clear();

        // SQLite saved the row outside the transaction; the cache still holds the rows from before it.
        Assert.Equal(2, await reader.Tags.CountAsync(Ct));
        Assert.Equal(0, host.Commands.Count);
    }
}
