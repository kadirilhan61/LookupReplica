// LookupReplica walkthrough on the EF Core InMemory provider.
// Run it with:  dotnet run --project samples/LookupReplica.Sample
//
// Every query prints one line from LookupReplica's Debug log:
//   green  "Answered from cache: ..."      the query ran in memory against the cached rows
//   yellow "Sent to database: <reason>"    EF Core ran the query as usual
//   purple                                 loading and reloading of lookup tables

using LookupReplica;
using LookupReplica.Sample;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// One in-memory database shared by every context in this process.
var databaseRoot = new InMemoryDatabaseRoot();
const string databaseName = "LookupReplicaSample";

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddProvider(new DemoLoggerProvider());
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("LookupReplica", LogLevel.Debug);

builder.Services.AddDbContext<SampleDbContext>(options => options
    .UseInMemoryDatabase(databaseName, databaseRoot)
    // Recommended with LookupReplica: entities from the cache cannot be tracked, so a tracking
    // query that returns entities goes to the database. Use AsTracking() to load a row you will update.
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
    .UseLookupReplica());

builder.Services.AddLookupReplica<SampleDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 1_000;
});

using var host = builder.Build();

DemoConsole.Step("0. Seed the database with plain EF Core (LookupReplica not involved)");
await SampleData.SeedAsync(databaseRoot, databaseName);
DemoConsole.Info("3 regions, 3 currencies, 4 countries, 2 orders");

DemoConsole.Step("1. Start the host: lookup tables are loaded into the cache");
await host.StartAsync();

await DemoConsole.RunAsync(host, "2. ToListAsync on a lookup table", async db =>
{
    foreach (var country in await db.Countries.OrderBy(c => c.Name).ToListAsync())
    {
        DemoConsole.Row($"{country.Code}  {country.Name}");
    }
});

await DemoConsole.RunAsync(host, "3. Where + FirstOrDefault with a variable (synchronous)", db =>
{
    var code = "TR";
    var country = db.Countries.Where(c => c.Code == code).FirstOrDefault();
    DemoConsole.Row(country?.Name);
    return Task.CompletedTask;
});

await DemoConsole.RunAsync(host, "4. CountAsync and AnyAsync", async db =>
{
    DemoConsole.Row($"countries in Europe: {await db.Countries.CountAsync(c => c.RegionId == 1)}");
    DemoConsole.Row($"uses euro: {await db.Currencies.AnyAsync(c => c.Code == "EUR")}");
});

await DemoConsole.RunAsync(host, "5. Join between two lookup tables", async db =>
{
    var rows = await (from country in db.Countries
                      join currency in db.Currencies on country.CurrencyId equals currency.Id
                      orderby country.Name
                      select new { country.Name, currency.Code }).ToListAsync();
    foreach (var row in rows)
    {
        DemoConsole.Row($"{row.Name} → {row.Code}");
    }
});

await DemoConsole.RunAsync(host, "6. Query on a regular table", async db =>
{
    DemoConsole.Row($"orders: {await db.Orders.CountAsync()}");
});

await DemoConsole.RunAsync(host, "7. Navigation property (not loaded in the cache)", async db =>
{
    var european = await db.Countries.Where(c => c.Region!.Name == "Europe").Select(c => c.Name).ToListAsync();
    DemoConsole.Row(string.Join(", ", european));
});

await DemoConsole.RunAsync(host, "8. Insert with SaveChanges: the table is reloaded", async db =>
{
    db.Countries.Add(new Country { Id = 5, Code = "IT", Name = "Italy", RegionId = 1, CurrencyId = 2 });
    await db.SaveChangesAsync();
});

await DemoConsole.RunAsync(host, "   ...a new request sees Italy, still from the cache", async db =>
{
    DemoConsole.Row($"countries: {await db.Countries.CountAsync()}");
});

await DemoConsole.RunAsync(host, "9. Update: AsTracking reads from the database, SaveChanges reloads", async db =>
{
    var turkiye = await db.Countries.AsTracking().SingleAsync(c => c.Code == "TR");
    turkiye.Name = "Türkiye Cumhuriyeti";
    await db.SaveChangesAsync();
});

await DemoConsole.RunAsync(host, "   ...a new request sees the new name, from the cache", async db =>
{
    DemoConsole.Row(await db.Countries.Where(c => c.Code == "TR").Select(c => c.Name).SingleAsync());
});

await DemoConsole.RunAsync(host, "10. BypassLookupCache forces the database", async db =>
{
    DemoConsole.Row($"countries: {await db.Countries.BypassLookupCache().CountAsync()}");
});

DemoConsole.Step("11. A change made outside EF Core (another service, a SQL script)");
await using (var outside = new SampleDbContext(SampleData.PlainOptions(databaseRoot, databaseName)))
{
    var japan = await outside.Countries.SingleAsync(c => c.Code == "JP");
    japan.Name = "Nippon";
    await outside.SaveChangesAsync();
}

DemoConsole.Info("Japan was renamed to Nippon behind LookupReplica's back");

await DemoConsole.RunAsync(host, "   ...the cache still has the old name", async db =>
{
    DemoConsole.Row(await db.Countries.Where(c => c.Code == "JP").Select(c => c.Name).SingleAsync());
});

DemoConsole.Step("   ...reload the table explicitly");
await host.Services.GetRequiredService<LookupTableLoader>().ReloadAsync(typeof(SampleDbContext), [typeof(Country)]);

await DemoConsole.RunAsync(host, "   ...now the cache has the new name", async db =>
{
    DemoConsole.Row(await db.Countries.Where(c => c.Code == "JP").Select(c => c.Name).SingleAsync());
});

await host.StopAsync();
Console.WriteLine();
