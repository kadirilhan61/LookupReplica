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
- Web test page sample with a manual test plan (`samples/LookupReplica.WebSample`).
- Support for .NET 8, 9, 10 and EF Core 8, 9, 10.
- `LookupReplica.StackExchangeRedis` package: `Distributed` and `Hybrid` cache modes over StackExchange.Redis.
- `UseStackExchangeRedis(...)` registration for a configuration string, `ConfigurationOptions` or an existing `IConnectionMultiplexer`.
- Pub/sub invalidation for `Hybrid` mode on the `{KeyPrefix}:invalidation` channel.
- Redis-backed tests, skipped automatically when no Redis server is reachable.
