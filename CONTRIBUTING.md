# Contributing to LookupReplica

Thanks for taking the time to contribute! Issues and pull requests in English or Turkish are welcome.

## Reporting a bug

Open an [issue](https://github.com/kadirilhan61/LookupReplica/issues/new/choose) with:

- the .NET, EF Core and database provider versions,
- the LINQ query and the entity it targets,
- what you expected and what happened (wrong result, exception, query went to the database when it should not).

A query that returns a **different result from the cache than from the database** is the most
important kind of bug: please include it even if you have a workaround.

## Development

Requirements: the .NET 8, 9 and 10 SDKs.

```bash
git clone https://github.com/kadirilhan61/LookupReplica.git
cd LookupReplica
dotnet build
dotnet test
```

The tests use in-memory SQLite and run against every target framework. A test checks two
things: that the result is right, and whether the query reached the database (`host.Commands.Count`).

Redis tests connect to `localhost:6379` by default, or to the address in the `LOOKUPREPLICA_REDIS`
environment variable. They are skipped when no Redis server is reachable, so Redis is optional for
local development:

```bash
docker run -d --rm -p 6379:6379 redis:7-alpine
dotnet test
```

## Project layout

| Path | Contents |
|---|---|
| `src/LookupReplica.Core` | Attribute, options, cache provider abstraction, in-memory provider. No dependencies. |
| `src/LookupReplica.EntityFrameworkCore` | Model marking, query compiler decorator, loader, change synchronization. |
| `src/LookupReplica.EntityFrameworkCore/Query` | Decides whether a query can run against the cache, and runs it. |
| `src/LookupReplica.EntityFrameworkCore/Sync` | Reloads tables after `SaveChanges`, transactions and bulk updates. |
| `src/LookupReplica.StackExchangeRedis` | Redis cache provider for `Distributed` and `Hybrid` modes with pub/sub invalidation. |
| `tests/LookupReplica.Tests` | xUnit tests. |
| `samples/LookupReplica.Sample` | Console walkthrough on the EF Core InMemory provider. |
| `samples/LookupReplica.WebSample` | Web test page on the EF Core InMemory provider. |

## Pull requests

1. Open an issue first for larger changes, so we can agree on the approach.
2. Add or update tests. A new query shape that is served from the cache needs a test that proves the
   cached result equals the database result.
3. Keep the build free of warnings (`TreatWarningsAsErrors` is on) and document new public API with XML comments.
4. Update `CHANGELOG.md` under *Unreleased*.

When in doubt, a query should go to the database: a slower correct answer is always better than a fast wrong one.
