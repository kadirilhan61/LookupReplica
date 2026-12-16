# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- `[LookupTable]` attribute and `IsLookupTable()` fluent API to mark lookup tables.
- `UseLookupReplica()` and `AddLookupReplica<TContext>()` registration.
- Query compiler decorator that answers supported LINQ queries on lookup tables from the cache, sync and async.
- Startup loading through a hosted service, `MaxRowCount` guard, fallback to the database when a table fails to load.
- Cache reload after `SaveChanges`, `ExecuteUpdate` and `ExecuteDelete`; transaction-aware (`BeginTransaction`, `TransactionScope`).
- `BypassLookupCache()` to force a query to the database.
- In-memory cache provider.
- Debug log per query (`LookupReplica.Query` category): answered from the cache, or sent to the database and why.
- Console sample on the EF Core InMemory provider (`samples/LookupReplica.Sample`).
- Web demo with a row-by-row database/cache comparison and a manual test plan (`samples/LookupReplica.WebSample`).
- Tracking queries that return entities go to the database, so updates to them are saved; scalar and projection results are still served from the cache.
- Reloads are ordered: an older read can never overwrite a newer one in the cache.
- Reloads after a commit cannot be canceled, so a request aborted after `SaveChanges` still refreshes the cache.
- `LookupSnapshot.Source` records the database the rows came from; queries on another database (for example one per tenant) are not answered from them.
- Support for .NET 8, 9, 10 and EF Core 8, 9, 10.
- `LookupReplica.StackExchangeRedis` package: `Distributed` and `Hybrid` cache modes over StackExchange.Redis.
- `UseStackExchangeRedis(...)` registration for a configuration string, `ConfigurationOptions` or an existing `IConnectionMultiplexer`.
- Pub/sub invalidation for `Hybrid` mode on the `{KeyPrefix}:invalidation` channel.
- Redis-backed tests, skipped automatically when no Redis server is reachable.
- `ILookupLoadLockProvider` and a Redis implementation: when several instances load tables at startup, only one reads each table from the database and the others wait for its snapshot.
- `RefreshInterval` option and a background service that periodically reloads lookup tables to pick up changes made outside EF Core.
- One cache per tenant database: cache keys include a password-free hash of the database connection string, so several tenant databases are cached side by side. `LoadAllAsync(DbContext)` and `ReloadAsync(DbContext, ...)` load a specific database, and `SaveChanges` reloads the database it wrote to.
- Global query filters are evaluated against cached rows using the current context's values; filtered lookup tables are cached with all rows, `IgnoreQueryFilters()` (including named filters on EF Core 10) is supported, and filters that need the database fall back to it.
- `CloneReturnedEntities` option: queries return copies of cached entities (including owned objects and collections) so changing a result cannot change the cache.
- Metrics and OpenTelemetry support: `lookupreplica.queries`, `lookupreplica.query.fallbacks`, `lookupreplica.cache.query.duration`, `lookupreplica.table.loads`, `lookupreplica.table.load.duration` and `lookupreplica.table.rows` on the `LookupReplica` meter, plus `lookupreplica.query` and `lookupreplica.load` activities on the `LookupReplica` activity source; names are exposed by `LookupReplicaDiagnostics`.

### Changed

- `Distributed` mode no longer downloads and deserializes the whole snapshot on every query (about 41 ms and 2.2 MB for 10,000 rows). Every query reads the snapshot's version, a few bytes at the start of the payload, and downloads the snapshot only when the version changed. Each instance now keeps a copy of each table in memory, as in `Hybrid` mode. The payload format is unchanged apart from a leading `Version` property, which older versions ignore.

- Queries answered from the cache run through a compiled delegate shared by every query of the same shape, instead of being compiled on every run: about 10 times faster (for example 320 µs → 29 µs for a lookup by code, 645 µs → 54 µs for a join of two lookup tables). Shapes that cannot be compiled this way still run in memory through LINQ to Objects.
- The Redis provider stores snapshots field by field, private fields included, with the type of each row. Snapshots written in the earlier format are ignored and reloaded.

### Fixed

- A query that meets a null value in memory (a method called on a null string, `.Value` of a null nullable, a left join that reads a missing row) is answered by the database instead of throwing `NullReferenceException`.
- A change saved inside a `TransactionScope` reloads the cache when the scope commits, also when the context was disposed before it; this used to throw `ObjectDisposedException` from the commit and leave the cache stale.
- Redis: entities with private setters, private or read-only fields, or no parameterless constructor lost those values, and rows of a derived type came back as the root type.
- Redis: a failed write or removal no longer leaves the older snapshot in use. The instance answers the table from the database and removes the key once Redis is reachable.
- A table whose load failed no longer throws a second error when the cache cannot remove it, which could stop the host from starting while Redis was down.
- Subqueries between lookup tables that a lambda captures, such as `db.Countries.Where(c => db.Regions.Any(...))`, `from c in db.Countries from r in db.Regions` or a captured query, are answered from the cache, as the README said; they used to go to the database.
- Redis `Hybrid` mode: a snapshot read from Redis while an invalidation arrived could be kept as the local copy and served after the change. While the invalidation channel is not subscribed, local copies are not used.
- Redis: the application starts while Redis is down. Connections LookupReplica creates use `AbortOnConnectFail = false` and, unless another backlog policy is set, `BacklogPolicy.FailFast`, so queries go to the database at once instead of waiting.
- Canceling the load of every table, at startup or for a periodic refresh (for example when the host stops), no longer removes the tables already cached.
- `CloneReturnedEntities` also copies complex type values, arrays (including `byte[]`), primitive collections and other mutable property values; changing them on a returned entity used to change the cached row for every later query.
- Queries answered from the cache no longer depend on the server's culture: `ToUpper()`/`ToLower()` run invariantly and `StartsWith`, `EndsWith`, `IndexOf`, `CompareTo` and `string.Compare` compare ordinally, as the database does. With tr-TR, `Name.ToUpper()` used to turn "i" into "İ" and return other rows than the database.
- A load that took longer than the Redis load lock's 30-second lease lost the lock, so another instance could load the same table at the same time. The lock is now renewed while the load runs.
- A table that grows past `MaxRowCount` between the count and the read is no longer read to the end: the read stops at the first row past the limit.
- A connection string built anew for every context, as per-tenant setups often do, is no longer parsed and hashed on every query.
- With the EF Core InMemory provider, databases with different names or `InMemoryDatabaseRoot`s now have their own cache entries; they used to share one, so a query could return another database's rows.

### Security

- Redis snapshots can no longer make the application create instances of arbitrary types. Type names in a payload were resolved with `Type.GetType` and only had to derive from the payload's own entity type, which could be `System.Object`; whoever could write to Redis could then create any type of the application without calling its constructor, with private fields of their choosing. Type names are now matched only against the lookup tables of the application's EF Core models and their derived types.
