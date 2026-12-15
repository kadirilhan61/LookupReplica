# LookupReplica

**Free, open-source caching for EF Core lookup tables.** Replicate countries, currencies, statuses and
other reference data into memory or Redis, and answer your existing LINQ queries on them without a
database round trip. MIT licensed, for .NET 8, 9 and 10 with EF Core 8, 9 and 10.

```csharp
// Your existing EF Core query. With LookupReplica it runs in memory: no SQL, no round trip.
var turkiye = await db.Countries.FirstOrDefaultAsync(c => c.Code == "TR");
```

## Quick start

```csharp
[LookupTable]                      // or modelBuilder.Entity<Country>().IsLookupTable();
public class Country { public int Id { get; set; } public string Code { get; set; } = ""; }

builder.Services.AddDbContext<AppDbContext>(options => options
    .UseSqlServer(connectionString)
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking) // recommended
    .UseLookupReplica());

builder.Services.AddLookupReplica<AppDbContext>();
```

- `Where`, `FirstOrDefault`, `ToList`, `Count`, `Any`, `Select`, joins between lookup tables and their
  async versions are answered from the cache.
- Anything the cache cannot answer exactly as the database would goes to the database as usual.
- `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` reload the table, after the transaction commits.
- One cache per database: each tenant database has its own cache entries.
- Global query filters are applied to cached rows with the current context's values.
- `CloneReturnedEntities` returns copies of cached entities so callers can change them safely.
- Metrics and activities for queries, database fallbacks and table loads over the `LookupReplica`
  meter and activity source, ready for OpenTelemetry.
- Turn on Debug logging for `LookupReplica` to see where each query was answered.

## Learn more

Documentation, samples, Redis distributed/hybrid cache modes and the roadmap are on GitHub:
**https://github.com/kadirilhan61/LookupReplica**

LookupReplica is open source. If it helps you, a ⭐ on GitHub helps others find it. Issues and pull
requests are welcome.
