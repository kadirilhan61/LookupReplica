// LookupReplica web sample on the EF Core InMemory provider.
// Run it with:  dotnet run --project samples/LookupReplica.WebSample
// Then open:    http://localhost:5080
//
// Every API response has the shape { "data": ..., "queries": [...] }. "queries" lists the
// LookupReplica log lines written during that request:
//   "Answered from cache: Country"        the query ran in memory against the cached rows
//   "Sent to database: <reason>"           EF Core ran the query as usual
//   "Loaded 5 rows of lookup table ..."    a lookup table was (re)loaded into the cache

using LookupReplica;
using LookupReplica.WebSample;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var queryLog = new QueryLog();
builder.Services.AddSingleton(queryLog);
builder.Logging.AddProvider(new QueryLogProvider(queryLog));
builder.Logging.AddFilter("LookupReplica", LogLevel.Debug);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

// Navigations are never loaded in this sample (a country's Region is null), so leave nulls out
// of the JSON rather than show "region": null next to a regionId.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);

builder.Services.AddDbContext<ShopDbContext>(options => options
    .UseInMemoryDatabase(SeedData.DatabaseName, SeedData.Root)
    // Recommended with LookupReplica: entities from the cache cannot be tracked, so a tracking
    // query that returns entities goes to the database. Use AsTracking() to load a row you will update.
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
    .UseLookupReplica());

builder.Services.AddLookupReplica<ShopDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 1_000;
});

var app = builder.Build();

// Seeded before the host starts, so LookupReplica's startup load finds the rows.
await SeedData.SeedAsync();

app.UseDefaultFiles();
app.UseStaticFiles();
app.Use(async (context, next) =>
{
    QueryLog.BeginRequest();
    await next(context);
});

var api = app.MapGroup("/api");

// ---- Lookup queries: answered from the cache -------------------------------------------------

api.MapGet("/countries", async (ShopDbContext db) =>
    Reply(await db.Countries.OrderBy(c => c.Name).ToListAsync()));

api.MapGet("/countries/{code}", async (string code, ShopDbContext db) =>
{
    var wanted = code.ToUpperInvariant();
    var country = await db.Countries.FirstOrDefaultAsync(c => c.Code == wanted);
    return country is null ? Error(StatusCodes.Status404NotFound, $"No country with code {wanted}") : Reply(country);
});

api.MapGet("/regions", async (ShopDbContext db) =>
    Reply(await db.Regions.OrderBy(r => r.Name).ToListAsync()));

api.MapGet("/currencies", async (ShopDbContext db) =>
    Reply(await db.Currencies.OrderBy(c => c.Code).ToListAsync()));

api.MapGet("/countries-with-currency", async (ShopDbContext db) =>
    Reply(await (from country in db.Countries
                 join currency in db.Currencies on country.CurrencyId equals currency.Id
                 orderby country.Name
                 select new { country = country.Name, currency = currency.Code }).ToListAsync()));

// ---- Queries the cache cannot answer: sent to the database -----------------------------------

api.MapGet("/regions/{name}/countries", async (string name, ShopDbContext db) =>
    Reply(await db.Countries.Where(c => c.Region!.Name == name).OrderBy(c => c.Name).Select(c => c.Name).ToListAsync()));

api.MapGet("/orders", async (ShopDbContext db) =>
    Reply(await db.Orders.OrderBy(o => o.Id).ToListAsync()));

api.MapGet("/statuses", async (ShopDbContext db) =>
    Reply(await db.Statuses.ToListAsync()));

api.MapGet("/database/countries", async (ShopDbContext db) =>
    Reply(await db.Countries.BypassLookupCache().OrderBy(c => c.Name).ToListAsync()));

// ---- Changes through EF Core: the table is reloaded ------------------------------------------

api.MapPost("/countries", async (CountryInput input, ShopDbContext db) =>
{
    var code = (input.Code ?? "").Trim().ToUpperInvariant();
    if (code.Length != 2 || !code.All(char.IsAsciiLetter) || string.IsNullOrWhiteSpace(input.Name))
    {
        return Error(StatusCodes.Status400BadRequest, "Code must have 2 letters and name must not be empty");
    }

    if (await db.Countries.AnyAsync(c => c.Code == code))
    {
        return Error(StatusCodes.Status409Conflict, $"Country {code} already exists");
    }

    var country = new Country
    {
        Id = await db.Countries.MaxAsync(c => c.Id) + 1,
        Code = code,
        Name = input.Name.Trim(),
        RegionId = input.RegionId,
        CurrencyId = input.CurrencyId,
    };
    db.Countries.Add(country);
    await db.SaveChangesAsync();
    return Reply(country);
});

api.MapPut("/countries/{code}", async (string code, RenameInput input, ShopDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(input.Name))
    {
        return Error(StatusCodes.Status400BadRequest, "Name must not be empty");
    }

    var wanted = code.ToUpperInvariant();
    var country = await db.Countries.AsTracking().SingleOrDefaultAsync(c => c.Code == wanted);
    if (country is null)
    {
        return Error(StatusCodes.Status404NotFound, $"No country with code {wanted}");
    }

    country.Name = input.Name.Trim();
    await db.SaveChangesAsync();
    return Reply(country);
});

api.MapDelete("/countries/{code}", async (string code, ShopDbContext db) =>
{
    var wanted = code.ToUpperInvariant();
    var country = await db.Countries.AsTracking().SingleOrDefaultAsync(c => c.Code == wanted);
    if (country is null)
    {
        return Error(StatusCodes.Status404NotFound, $"No country with code {wanted}");
    }

    db.Countries.Remove(country);
    await db.SaveChangesAsync();
    return Reply(new { deleted = wanted });
});

// ---- A change behind LookupReplica's back, and an explicit reload ----------------------------

api.MapPost("/outside/countries/{code}/rename", async (string code, RenameInput input) =>
{
    if (string.IsNullOrWhiteSpace(input.Name))
    {
        return Error(StatusCodes.Status400BadRequest, "Name must not be empty");
    }

    var wanted = code.ToUpperInvariant();
    await using var plain = SeedData.CreatePlainContext();
    var country = await plain.Countries.SingleOrDefaultAsync(c => c.Code == wanted);
    if (country is null)
    {
        return Error(StatusCodes.Status404NotFound, $"No country with code {wanted}");
    }

    country.Name = input.Name.Trim();
    await plain.SaveChangesAsync();
    return Reply(new { renamed = wanted, name = country.Name, note = "Written without LookupReplica: the cache was not told." });
});

api.MapPost("/cache/reload", async (LookupTableLoader loader) =>
{
    await loader.LoadAllAsync<ShopDbContext>();
    return Reply(new { reloaded = true });
});

// ---- Inspection ------------------------------------------------------------------------------

api.MapGet("/cache", (ShopDbContext db, ILookupCacheProvider cache, LookupReplicaOptions options) =>
{
    using var quiet = QueryLog.Quiet();
    return Reply(db.Model.GetEntityTypes()
        .Where(e => e.BaseType is null && e.IsLookupTable())
        .OrderBy(e => e.ClrType.Name)
        .Select(e =>
        {
            var key = LookupCacheKeys.For(options.KeyPrefix, db, e.Name);
            var snapshot = cache.Get(key);
            return new
            {
                table = e.ClrType.Name,
                key,
                cached = snapshot is not null,
                rowCount = snapshot?.Count,
                loadedAt = snapshot?.LoadedAt,
                rows = snapshot?.Items,
            };
        })
        .ToList());
});

// Every lookup table compared row by row: in the database, in the cache, and whether they match.
// The page calls this after every action; its queries are left out of the log.
api.MapGet("/status", async (ShopDbContext db, ILookupCacheProvider cache, LookupReplicaOptions options) =>
{
    using var quiet = QueryLog.Quiet();
    return Reply(new[]
    {
        await TableStatus.ForAsync(db.Countries, db, cache, options),
        await TableStatus.ForAsync(db.Regions, db, cache, options),
        await TableStatus.ForAsync(db.Currencies, db, cache, options),
        await TableStatus.ForAsync(db.Statuses, db, cache, options),
    });
});

api.MapGet("/log", (QueryLog log) => Results.Ok(log.Recent));

// Another port: dotnet run --project samples/LookupReplica.WebSample -- --urls http://localhost:5081
app.Run(app.Configuration["urls"] ?? "http://localhost:5080");

static IResult Reply(object? data) => Results.Ok(new { data, queries = QueryLog.RequestEntries() });

static IResult Error(int status, string message)
    => Results.Json(new { error = message, queries = QueryLog.RequestEntries() }, statusCode: status);

internal sealed record CountryInput(string? Code, string? Name, int RegionId, int CurrencyId);

internal sealed record RenameInput(string? Name);
