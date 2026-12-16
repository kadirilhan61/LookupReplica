<div align="center">

# LookupReplica

**Free, open-source caching for EF Core lookup tables.**<br>
Replicate countries, currencies, statuses and other reference data into memory or Redis,
and answer your existing LINQ queries on them without a database round trip.

[![CI](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml/badge.svg)](https://github.com/kadirilhan61/LookupReplica/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/LookupReplica.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![NuGet downloads](https://img.shields.io/nuget/dt/LookupReplica.EntityFrameworkCore.svg?label=downloads)](https://www.nuget.org/packages/LookupReplica.EntityFrameworkCore)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010-512BD4)
![EF Core](https://img.shields.io/badge/EF%20Core-8%20%7C%209%20%7C%2010-512BD4)
[![PRs welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](CONTRIBUTING.md)
[![GitHub stars](https://img.shields.io/github/stars/kadirilhan61/LookupReplica?style=social)](https://github.com/kadirilhan61/LookupReplica/stargazers)

**English** · [Türkçe](README.tr.md)

</div>

---

Every application has them: countries, currencies, statuses, categories, units. Small tables that
are read on almost every request and change a few times a year. LookupReplica keeps a copy of
them next to your application and serves your existing EF Core queries from that copy.

```csharp
// Your existing EF Core query. With LookupReplica it runs in memory: no SQL, no round trip.
var turkiye = await db.Countries.FirstOrDefaultAsync(c => c.Code == "TR");
```

> [!TIP]
> **LookupReplica is open source under the MIT license and free for any use, commercial included.**
> If it saves your database some work, please **[⭐ star the repository](https://github.com/kadirilhan61/LookupReplica/stargazers)**.
> Stars help other .NET developers find the project and keep it going.

> **Status: early preview.** In-memory, Distributed and Hybrid (Redis) modes are complete and
> tested on EF Core 8, 9 and 10. See the [roadmap](#roadmap) for what is next. Feedback and
> contributions are welcome.

## Why LookupReplica?

- **Your code stays the same.** No repository wrappers, no `GetOrCreate` calls around every query:
  mark the table and keep writing LINQ.
- **Correct before fast.** A query is answered from the cache only when the cache gives exactly the
  answer the database would. Anything else goes to the database, as if LookupReplica were not there.
- **Never stale after your own writes.** `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` reload
  the table, after the transaction commits.
- **You can see what it does.** One Debug log line per query says whether the cache answered it, or
  why the database did.

## Features

- **Mark a table, done.** Use `[LookupTable]` on the entity or `.IsLookupTable()` in `OnModelCreating`.
- **No query changes.** `Where`, `FirstOrDefault`, `ToList`, `Count`, `Any`, `Select`, `OrderBy`,
  joins between lookup tables, and their async versions are answered from the cache.
- **Safe fallback.** Anything the cache cannot answer correctly goes to the database as usual:
  navigation properties, `Include`, tracked entities, `EF.Functions`, raw SQL, joins with other tables.
- **Stays in sync with EF Core.** `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete` on a lookup
  table reload it. Inside a transaction the reload waits for the commit, and a rollback never reaches the cache.
- **Safe under load.** Concurrent reloads never let an older read overwrite a newer one, and a request
  canceled after its commit still reloads the cache.
- **One cache per database.** Each database, for example each tenant's, has its own cached
  snapshots. A change reloads the database it was saved to, never another tenant's cache.
- **Global query filters.** Filtered lookup tables are cached with all their rows; EF Core's query
  filter, with the current context's values, is applied to the cached rows.
- **Optional cloning.** Set `CloneReturnedEntities` to return copies of cached entities, so changing
  a query result never changes the cache or another query's result.
- **Observable.** Metrics and activities for cache hits, database fallbacks and table loads, ready for
  OpenTelemetry.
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
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking) // recommended, see below
    .UseLookupReplica());

builder.Services.AddLookupReplica<AppDbContext>(options =>
{
    options.Mode = LookupCacheMode.InMemory;
    options.MaxRowCount = 10_000;
});
```

Entities from the cache cannot be tracked by EF Core, so a **tracking** query that returns entities
goes to the database (one that returns scalars or projections, such as `Count` or `Select(c => c.Name)`,
is still answered from the cache). Make no-tracking the default as above, or add `AsNoTracking()` to
lookup queries. Load a row you are going to update with `AsTracking()`.

**3. Query as usual**

```csharp
var european = await db.Countries.Where(c => c.RegionId == 1).ToListAsync(); // cache
var count    = await db.Countries.CountAsync();                               // cache
var orders   = await db.Orders.Where(o => o.CountryId == 1).ToListAsync();   // database

var row = await db.Countries.AsTracking().SingleAsync(c => c.Code == "TR");   // database, tracked
row.Name = "Türkiye";
await db.SaveChangesAsync();                                                  // Country is reloaded
```

## Try the samples

**Web demo.** A page that shows, for every row, the value in the database, the value in the cache and
whether they match. Add, rename and delete countries, change one behind LookupReplica's back, and watch
each action explained step by step.

```bash
dotnet run --project samples/LookupReplica.WebSample
```

Then open http://localhost:5080. A manual test plan (Turkish) is in
[samples/LookupReplica.WebSample/TEST-PLAN.tr.md](samples/LookupReplica.WebSample/TEST-PLAN.tr.md).

**Console walkthrough.** The same story as a script: startup loading, cached queries, queries that go to
the database and why, and reloads after `SaveChanges`.

```bash
dotnet run --project samples/LookupReplica.Sample
```

```
▶ 2. ToListAsync on a lookup table
    ↳ Answered from cache: Country
▶ 7. Navigation property (not loaded in the cache)
    ↳ Sent to database: navigation Country.Region is not loaded in the cache
▶ 8. Insert with SaveChanges: the table is reloaded
    ↳ Loaded 5 rows of lookup table Country.
```

Both samples use the EF Core InMemory provider, so they need no database.

## Seeing where a query was answered

Turn on Debug logging for the `LookupReplica` category, and every query on a lookup table writes
one line: `Answered from cache: Country` or `Sent to database: <reason>`.

```json
{ "Logging": { "LogLevel": { "LookupReplica": "Debug" } } }
```

## Metrics and OpenTelemetry

LookupReplica publishes metrics to the `LookupReplica` meter and traces to the `LookupReplica`
activity source, using the standard .NET `System.Diagnostics.Metrics` and `ActivitySource` APIs.
Collect them with OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter(LookupReplicaDiagnostics.MeterName))
    .WithTracing(tracing => tracing.AddSource(LookupReplicaDiagnostics.ActivitySourceName));
```

| Metric | Type | Tags | Description |
|---|---|---|---|
| `lookupreplica.queries` | Counter | `lookupreplica.outcome` (`cache`/`database`), `lookupreplica.tables` | Queries on lookup tables |
| `lookupreplica.query.fallbacks` | Counter | `lookupreplica.reason` | Queries sent to the database and why |
| `lookupreplica.cache.query.duration` | Histogram (s) | `lookupreplica.outcome`, `lookupreplica.tables` | Time spent answering from cached rows |
| `lookupreplica.table.loads` | Counter | `lookupreplica.table`, `lookupreplica.outcome` | Table loads (`loaded`, `too_large`, `skipped`, `failed`, `canceled`, `loaded_by_other`, `missing_after_load`) |
| `lookupreplica.table.load.duration` | Histogram (s) | `lookupreplica.table`, `lookupreplica.outcome` | Time spent loading a table |
| `lookupreplica.table.rows` | Histogram | `lookupreplica.table` | Rows read when a table was loaded |

Activities: `lookupreplica.query` (tags `lookupreplica.outcome`, `lookupreplica.tables` and, for a
fallback, `lookupreplica.reason`) and `lookupreplica.load` (tags `lookupreplica.table`,
`lookupreplica.outcome` and `lookupreplica.rows` when loaded).

## How it works

```
db.Countries.Where(c => c.Code == "TR").FirstOrDefault()
        │
        ▼
LookupQueryCompiler  (decorates EF Core's IQueryCompiler)
   ├─ Does every table in the query belong to a cached lookup table?
   ├─ Does it use only operators that give the same answer in memory?
   │
   ├─ yes → the table is replaced with the cached rows and a compiled LINQ-to-Objects delegate runs the query
   └─ no  → EF Core's own compiler translates it to SQL, as if LookupReplica were not there
```

LookupReplica wraps EF Core's query compiler with the decorator pattern, so it sees every LINQ
query, sync or async, before EF Core translates it. `Where` and `ToList` are extension methods
and cannot be overridden; the query compiler is the one place every query passes through.

Compiling an expression tree is the slowest part of running a query in memory, so LookupReplica
compiles each query *shape* once. Constants and captured variables become parameters, so
`c.Code == code` is compiled on its first run and reused for every other `code`. Shapes it cannot
compile this way still run in memory, through LINQ to Objects' own query provider.

On a 250-row table (Apple M-series, .NET 10, in-memory SQLite as the database for comparison):

| Query | From the cache | From the database |
|---|---|---|
| `FirstOrDefault(c => c.Code == code)` | ~11–30 µs | ~80 µs |
| `Where(...).ToList()` | ~27 µs | |
| `Count()` | ~14 µs | |
| Join of two lookup tables | ~54 µs | |

A real database adds a network round trip, so the gap there is larger.

## What is served from the cache

| Query | Served from |
|---|---|
| `Where`, `Select`, `OrderBy`, `First(OrDefault)`, `Single(OrDefault)`, `Any`, `All`, `Count`, `Sum`, `Min`, `Max`, `Skip`, `Take`, `Distinct`, `GroupBy`... | cache |
| Async versions (`ToListAsync`, `FirstOrDefaultAsync`, `CountAsync`, `AsAsyncEnumerable`...) | cache |
| Joins and subqueries between lookup tables | cache |
| `AsNoTracking`, `TagWith` | cache (they do not change the result) |
| Global query filters | cache (applied to cached rows with the current context's values) |
| `IgnoreQueryFilters` | cache (returns the rows the filter would hide) |
| A tracking query that returns scalars or projections without entities | cache |
| A tracking query that returns entities, `AsTracking()` | database |
| Navigation properties (`c.Region.Name`), `Include` | database |
| Any query that also reads a non-lookup table | database |
| `EF.Functions`, `EF.Property`, `FromSql`, user-defined DB functions | database |
| `.BypassLookupCache()` | database |
| A table that is not loaded yet, is over `MaxRowCount`, or failed to load | database |
| A context connected to a database whose lookup tables are not loaded yet | database |

## Keeping the cache in sync

| Change | What happens |
|---|---|
| `SaveChanges(Async)` touching a lookup table | That table is reloaded right after the save |
| Same, inside `BeginTransaction` | Reloaded after `Commit`; dropped on `Rollback` |
| Same, inside a `TransactionScope` | Reloaded when the scope commits |
| `ExecuteUpdate(Async)` / `ExecuteDelete(Async)` | That table is reloaded |
| Change made outside EF Core (SQL script, another service, `Database.ExecuteSql`) | Call `LookupTableLoader.ReloadAsync(...)`, or set `RefreshInterval` to reload periodically |
| A `DbTransaction` you passed to `UseTransaction` and commit yourself | EF Core does not see that commit: call `ReloadAsync(...)` after it |

```csharp
// After a change made outside this application:
await loader.ReloadAsync(typeof(AppDbContext), new[] { typeof(Country) });

// Load or reload one tenant's database:
await loader.LoadAllAsync(tenantDb);
await loader.ReloadAsync(tenantDb, new[] { typeof(Country) });
```

## Options

| Option | Default | Description |
|---|---|---|
| `Mode` | `InMemory` | `InMemory`, `Distributed` or `Hybrid` |
| `KeyPrefix` | `lookupreplica` | Prefix of every cache key |
| `MaxRowCount` | `10000` | Tables with more rows are not cached |
| `LoadOnStartup` | `true` | Load every lookup table when the host starts |
| `ThrowOnLoadFailure` | `false` | Throw instead of logging when a table cannot be loaded |
| `RefreshInterval` | `null` | How often to reload every lookup table in the background for changes made outside EF Core; `null` disables it |
| `CloneReturnedEntities` | `false` | Return copies of cached entities so callers can change them without changing the cache |

## Cache modes

| Mode | Where the rows live | Status |
|---|---|---|
| `InMemory` | Each application instance's memory | ✅ available |
| `Distributed` | Redis as the only shared copy; every query checks its version | ✅ available |
| `Hybrid` | Redis as the shared copy plus an in-memory copy per instance, refreshed over Redis pub/sub | ✅ available |

Redis cannot run LINQ, so queries always run in memory. In `Distributed` mode every query reads the
version of the table's snapshot from Redis, a few bytes, and downloads the snapshot only when the
version differs from the copy the instance read last; each query therefore sees the latest snapshot in
Redis. In `Hybrid` mode queries use the local copy without asking Redis, and Redis pub/sub keeps the
instances in step. Both modes keep a copy of each table in every instance's memory.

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

A connection LookupReplica creates is opened with `AbortOnConnectFail = false` and, unless you set
another backlog policy, `BacklogPolicy.FailFast`. The application starts while Redis is down, and
queries go to the database at once instead of waiting for Redis. Use the same settings for a
connection you pass in.

- Snapshots are stored in Redis under the same keys as the in-memory cache (`{KeyPrefix}:{context}:{entity}`),
  serialized as JSON field by field, private fields included. Entities with private setters, without a
  parameterless constructor or of a derived type come back exactly as they were loaded. A snapshot
  written by an older version of LookupReplica is ignored, and its queries go to the database until
  the table is loaded again.
- A snapshot can only create instances of the lookup tables' own entity types and their derived types.
  Type names in a payload are matched against the lookup tables of the application's EF Core models,
  never loaded by name, so whoever can write to Redis cannot make the application instantiate any
  other type. Still, keep Redis private to your application, as its contents are served to queries.
- If a write to Redis fails, the instance answers that table from the database and removes the key from
  Redis as soon as it can, so that no instance keeps reading the older snapshot.
- In `Hybrid` mode, each instance keeps a local copy and invalidates it over the
  `{KeyPrefix}:invalidation` pub/sub channel when another instance saves or removes a table. The next
  query reloads the snapshot from Redis. Until the channel is subscribed, for example while Redis was
  down at startup, the instance reads Redis on every query, as in `Distributed` mode.
- A different `KeyPrefix` isolates both the keys and the pub/sub channel, so several applications can
  share one Redis server.
- When several instances load the same table at startup, a Redis lock (`{key}:load-lock`) lets one
  instance read the rows from the database while the others wait for the snapshot. The instance that
  holds the lock renews it while the load runs, so a slow load keeps it; if that instance stops, the
  lock expires after 30 seconds.

## Things to know

- **Tracked entities come from the database.** See [Quick start](#quick-start): make no-tracking the
  default, or use `AsNoTracking()` on lookup queries.
- **Treat cached entities as read-only by default.** No-tracking queries return the same cached
  instances; changing one without saving changes what other queries see. Set
  `CloneReturnedEntities = true` if callers need to change returned entities; each query then gets
  its own copies, including owned objects and collections, complex type values, arrays and primitive
  collections.
- **Null values follow the database.** SQL carries a null through an expression where LINQ to Objects
  throws: a method called on a null string, `.Value` of a null nullable, or a left join that reads a
  missing row. A query that meets such a value in memory is answered by the database, so its result is
  the database's. Check for null first (`c.Note != null && c.Note.Contains("x")`) to keep it in the cache.
- **String comparison and ordering follow .NET, not the database.** `c.Code == "tr"` is case-sensitive in
  memory while a SQL Server collation may ignore case, and `OrderBy(c => c.Name)` sorts with the current
  culture rather than the column's collation. The server's culture does not change other results:
  `ToUpper()` and `ToLower()` run as `ToUpperInvariant()` and `ToLowerInvariant()`, and `StartsWith`,
  `EndsWith`, `IndexOf`, `CompareTo` and `string.Compare` compare ordinally, so an application running
  with tr-TR does not turn "i" into "İ".
- **One database per tenant.** Each database has its own cache entries, keyed by a password-free hash
  of its connection string. Load a tenant with `LoadAllAsync(tenantDb)`; `SaveChanges` reloads the
  tenant that saved. Queries on a tenant whose tables are not loaded yet go to the database, and
  periodic refresh reloads the context's default database.
- **Global query filters are evaluated in memory with the current context's values.** A filter that
  needs the database (navigation properties, `EF.Functions`, subqueries) sends the query to the
  database. `IgnoreQueryFilters()` and, on EF Core 10, ignoring named filters by key are supported.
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
- [x] Distributed lock so that only one instance loads a table from the database
- [x] Periodic refresh for changes made outside EF Core
- [x] A cache per tenant database
- [x] Global query filters
- [x] Optional cloning of returned entities
- [x] Metrics and OpenTelemetry
- [x] Compiled expression cache for faster in-memory queries

Want one of these sooner? Open an issue or vote on an existing one with 👍.

## Open source and community

LookupReplica is built in the open and welcomes contributions of every size: a bug report, a
documentation fix, a test, or a whole feature from the roadmap.

- 🐛 **Found a bug or have an idea?** [Open an issue](https://github.com/kadirilhan61/LookupReplica/issues/new/choose).
- 💬 **Questions and ideas:** [GitHub Discussions](https://github.com/kadirilhan61/LookupReplica/discussions).
- 🛠️ **Want to contribute?** Start with [CONTRIBUTING.md](CONTRIBUTING.md) and issues labeled
  [`good first issue`](https://github.com/kadirilhan61/LookupReplica/issues?q=is%3Aissue+is%3Aopen+label%3A%22good+first+issue%22).
- 🔒 **Security issue?** Please report it privately, as described in [SECURITY.md](SECURITY.md).
- 🤝 Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md).

```bash
git clone https://github.com/kadirilhan61/LookupReplica.git
cd LookupReplica
dotnet test   # runs the tests on .NET 8, 9 and 10
```

### Support the project

- ⭐ **Star the repository**: it is the simplest way to help others discover LookupReplica.
- 📣 **Share it** with your team, or write about how you use it.
- 🧪 **Try the preview** and tell us what is missing.

### Contributors

<a href="https://github.com/kadirilhan61/LookupReplica/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=kadirilhan61/LookupReplica" alt="Contributors">
</a>

### Star history

<a href="https://star-history.com/#kadirilhan61/LookupReplica&Date">
  <img src="https://api.star-history.com/svg?repos=kadirilhan61/LookupReplica&type=Date" alt="Star history chart" width="600">
</a>

## License

LookupReplica is open source software licensed under the [MIT License](LICENSE).
© Kadir İlhan and contributors.
