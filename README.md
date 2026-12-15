<div align="center">

# LookupReplica

**Replicate your EF Core lookup tables into memory or Redis, and answer LINQ queries on them without touching the database.**

[![CI](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml/badge.svg)](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/LookupReplica.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010-512BD4)
![EF Core](https://img.shields.io/badge/EF%20Core-8%20%7C%209%20%7C%2010-512BD4)

**English** · [Türkçe](README.tr.md)

</div>

---

Every application has them: countries, currencies, statuses, categories, units. Small tables that
are read on almost every request and change a few times a year. LookupReplica keeps a copy of
them next to your application and serves your existing EF Core queries from that copy.

```csharp
// Unchanged application code. With LookupReplica this runs in memory, with zero SQL.
var turkiye = await db.Countries.FirstOrDefaultAsync(c => c.Code == "TR");
```

> **Status: early preview.** In-memory, Distributed and Hybrid (Redis) modes are complete and
> tested on EF Core 8, 9 and 10. See the [roadmap](#roadmap) for what is next. Feedback and
> contributions are welcome.

## Features

- **Mark a table, done.** Use `[LookupTable]` on the entity or `.IsLookupTable()` in `OnModelCreating`.
- **No query changes.** `Where`, `FirstOrDefault`, `ToList`, `Count`, `Any`, `Select`, `OrderBy`,
  joins between lookup tables, and their async versions are answered from the cache.
- **Safe fallback.** Anything the cache cannot answer correctly goes to the database as usual:
  navigation properties, `Include`, tracking queries, `EF.Functions`, raw SQL, joins with other tables.
- **Stays in sync with EF Core.** `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` on a lookup
  table reload it. Inside a transaction the reload waits for the commit, and a rollback never reaches the cache.
- **Loaded at startup.** Tables are read once while the host starts.
- **Guard rails.** A table with more rows than `MaxRowCount` is not cached. A table that fails to load
  falls back to the database.
- **Cache modes.** `InMemory` in process, or `Distributed` and `Hybrid` backed by Redis through
  `LookupReplica.StackExchangeRedis`.

## Installation

```bash
dotnet add package LookupReplica.EntityFrameworkCore --prerelease
```

The `[LookupTable]` attribute lives in the dependency-free `LookupReplica.Core` package, so your
domain project can reference it without referencing EF Core.

For Redis modes, also install the StackExchange.Redis provider:

```bash
dotnet add package LookupReplica.StackExchangeRedis --prerelease
```

## Quick start

**1. Mark your lookup tables**

```csharp
[LookupTable]
public class Country
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

// or, in OnModelCreating:
modelBuilder.Entity<Currency>().IsLookupTable();
```

**2. Register LookupReplica**

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options
    .UseSqlServer(connectionString)
    .UseLookupReplica());

builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 10_000;
});
```

**3. Query as usual**

```csharp
var european = await db.Countries.Where(c => c.RegionId == 1).ToListAsync(); // cache
var count    = await db.Countries.CountAsync();                               // cache
var orders   = await db.Orders.Where(o => o.CountryId == 1).ToListAsync();   // database
```

## Try the sample

A console walkthrough on the EF Core InMemory provider shows every step: startup loading, cached
queries, queries that go to the database and why, and reloads after `SaveChanges`.

```bash
dotnet run --project samples/LookupReplica.Sample
```

Prefer clicking? `samples/LookupReplica.WebSample` serves a test page at http://localhost:5080 with the
cache content, the real database rows and the source of every query side by side.

```bash
dotnet run --project samples/LookupReplica.WebSample
```

```
▶ 2. ToListAsync on a lookup table
    ↳ Answered from cache: Country
▶ 7. Navigation property (not loaded in the cache)
    ↳ Sent to database: navigation Country.Region is not loaded in the cache
▶ 8. Insert with SaveChanges: the table is reloaded
    ↳ Loaded 5 rows of lookup table Country.
```

## Seeing where a query was answered

Turn on Debug logging for the `LookupReplica` category, and every query on a lookup table writes
one line: `Answered from cache: Country` or `Sent to database: <reason>`.

```json
{ "Logging": { "LogLevel": { "LookupReplica": "Debug" } } }
```

## How it works

```
db.Countries.Where(c => c.Code == "TR").FirstOrDefault()
        │
        ▼
LookupQueryCompiler  (decorates EF Core's IQueryCompiler)
   ├─ Does every table in the query belong to a cached lookup table?
   ├─ Does it use only operators that give the same answer in memory?
   │
   ├─ yes → the table is replaced with the cached rows and LINQ-to-Objects runs the query
   └─ no  → EF Core's own compiler translates it to SQL, as if LookupReplica were not there
```

LookupReplica wraps EF Core's query compiler with the decorator pattern, so it sees every LINQ
query, sync or async, before EF Core translates it. `Where` and `ToList` are extension methods
and cannot be overridden; the query compiler is the one place every query passes through.

## What is served from the cache

| Query | Served from |
|---|---|
| `Where`, `Select`, `OrderBy`, `First(OrDefault)`, `Single(OrDefault)`, `Any`, `All`, `Count`, `Sum`, `Min`, `Max`, `Skip`, `Take`, `Distinct`, `GroupBy`... | cache |
| Async versions (`ToListAsync`, `FirstOrDefaultAsync`, `CountAsync`, `AsAsyncEnumerable`...) | cache |
| Joins and subqueries between lookup tables | cache |
| `AsNoTracking`, `TagWith`, `IgnoreQueryFilters` | cache (they do not change the result) |
| Navigation properties (`c.Region.Name`), `Include` | database |
| `AsTracking()` (when you need to update the entity) | database |
| Any query that also reads a non-lookup table | database |
| `EF.Functions`, `EF.Property`, `FromSql`, user-defined DB functions | database |
| `.BypassLookupCache()` | database |
| A table that is not loaded yet, is over `MaxRowCount`, or failed to load | database |

## Keeping the cache in sync

| Change | What happens |
|---|---|
| `SaveChanges(Async)` touching a lookup table | That table is reloaded right after the save |
| Same, inside `BeginTransaction` | Reloaded after `Commit`; dropped on `Rollback` |
| Same, inside a `TransactionScope` | Reloaded when the scope commits |
| `ExecuteUpdate(Async)` / `ExecuteDelete(Async)` | That table is reloaded |
| Change made outside EF Core (SQL script, another service) | Call `LookupTableLoader.ReloadAsync(...)` (periodic refresh is on the roadmap) |

```csharp
// After a change made outside this application:
await loader.ReloadAsync(typeof(AppDbContext), new[] { typeof(Country) });
```

## Options

| Option | Default | Description |
|---|---|---|
| `Mode` | `InMemory` | `InMemory`, `Distributed` or `Hybrid` |
| `KeyPrefix` | `lookupreplica` | Prefix of every cache key |
| `MaxRowCount` | `10000` | Tables with more rows are not cached |
| `LoadOnStartup` | `true` | Load every lookup table when the host starts |
| `ThrowOnLoadFailure` | `false` | Throw instead of logging when a table cannot be loaded |

## Cache modes

| Mode | Where the rows live | Status |
|---|---|---|
| `InMemory` | Each application instance's memory | ✅ available |
| `Distributed` | Redis only, read on every query | ✅ available |
| `Hybrid` | Redis as the shared copy plus an in-memory copy per instance, refreshed over Redis pub/sub | ✅ available |

Redis cannot run LINQ, so queries always run in memory. In `Distributed` mode the rows come from Redis
on every query; in `Hybrid` mode they come from the local copy, and Redis keeps the instances in step.

## Redis (Distributed and Hybrid)

Register the Redis provider on the builder returned by `AddLookupReplica`:

```csharp
builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.Hybrid; // or LookupCacheMode.Distributed
}).UseStackExchangeRedis("localhost:6379");
```

`UseStackExchangeRedis` accepts a configuration string, `ConfigurationOptions`, or an existing
`IConnectionMultiplexer` that you manage. When LookupReplica creates the connection, it disposes it too.

- Snapshots are stored in Redis under the same keys as the in-memory cache (`{KeyPrefix}:{context}:{entity}`),
  serialized as JSON.
- In `Hybrid` mode, each instance keeps a local copy and invalidates it over the
  `{KeyPrefix}:invalidation` pub/sub channel when another instance saves or removes a table. The next
  query reloads the snapshot from Redis.
- A different `KeyPrefix` isolates both the keys and the pub/sub channel, so several applications can
  share one Redis server.

## Things to know

- **Cached entities are not tracked.** To update a lookup row, load it with `AsTracking()`, which goes to
  the database. A default tracking query on a lookup table is answered from the cache, untracked.
- **Treat cached entities as read-only.** Every query returns the same cached instances; changing one
  without saving changes what other queries see.
- **String comparison follows C#, not the database.** `c.Code == "tr"` is case-sensitive in memory, while
  a SQL Server collation may ignore case.
- **Entities with a global query filter are not cached yet.** Their queries go to the database.
- **Mark the root of an inheritance hierarchy.** Queries on derived types are answered from the root's rows.

## Compatibility

| | Supported |
|---|---|
| .NET | 8, 9, 10 |
| EF Core | 8, 9, 10 |
| Providers | SQL Server, PostgreSQL, MySQL, SQLite, Oracle and other relational providers; the EF Core InMemory provider |

## Roadmap

- [x] Lookup marking with an attribute or the fluent API
- [x] Startup loading, `MaxRowCount`, fallback on load failure
- [x] Query interception through the EF Core query compiler, sync and async
- [x] Sync with `SaveChanges`, transactions, `ExecuteUpdate` and `ExecuteDelete`
- [x] `LookupReplica.StackExchangeRedis`: `Distributed` and `Hybrid` modes, pub/sub invalidation
- [ ] Distributed lock so that only one instance loads a table from the database
- [ ] Periodic refresh for changes made outside EF Core
- [ ] Global query filters
- [ ] Optional cloning of returned entities
- [ ] Metrics and OpenTelemetry
- [ ] Compiled expression cache for faster in-memory queries

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md).

```bash
dotnet test   # runs the tests on .NET 8, 9 and 10
```

If LookupReplica is useful to you, a ⭐ on GitHub helps others find it.

## License

[MIT](LICENSE) © Kadir İlhan
