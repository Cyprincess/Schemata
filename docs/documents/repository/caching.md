# Repository caching

Select `UseQueryCache()` on the repository builder to register scalar query caching and
commit-time invalidation. See [query cache](../entity/query-cache.md) for the generation
protocol and supported query forms.

## Where the code lives

| Item                        | Path                                                                          |
| --------------------------- | ----------------------------------------------------------------------------- |
| `UseQueryCache` extension   | `src/Schemata.Entity.Cache/Extensions/SchemataRepositoryBuilderExtensions.cs` |
| Cache advisors              | `src/Schemata.Entity.Cache/Advisors/`                                         |
| `SchemataQueryCacheOptions` | `src/Schemata.Entity.Cache/SchemataQueryCacheOptions.cs`                      |
| `ICacheProvider`            | `src/Schemata.Caching.Skeleton/ICacheProvider.cs`                             |

## Enabling query caching

```csharp
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

services.AddMemoryCacheProvider();
services.AddRepository<Book, EfCoreRepository<AppDbContext, Book>>()
        .UseQueryCache(o => o.Ttl = TimeSpan.FromMinutes(10));
```

`UseQueryCache` registers three open-generic scoped advisors in the service collection. This
activates caching for the eligible repositories in that collection, not just the type used for the
builder call:

| Advisor                       | Interface                       | Order       |
| ----------------------------- | ------------------------------- | ----------- |
| `AdviceQueryCache<,,>`        | `IRepositoryQueryAdvisor<,,>`   | 100,000,000 |
| `AdviceResultCache<,,>`       | `IRepositoryResultAdvisor<,,>`  | 100,000,000 |
| `AdviceCommittedEvictCache<>` | `IRepositoryCommittedAdvisor<>` | 900,000,000 |

The advisors resolve `ICacheProvider` through each operation's `AdviceContext.ServiceProvider`.
Query reads, result fills, and generation changes use that operation's cache outlet.

Register the backend separately. Choose in-process memory for one process or shared Redis for
cross-process invalidation.

## Options

`SchemataQueryCacheOptions` (configured via `UseQueryCache(o => ...)`):

| Property | Default   | Description                                                                |
| -------- | --------- | -------------------------------------------------------------------------- |
| `Ttl`    | 5 minutes | Absolute lifetime of cached results; generation metadata does not expire.  |

## Per-operation cache options

| Option                | Effect                                                                 |
| --------------------- | ---------------------------------------------------------------------- |
| `IgnoreCache`         | Passed on a query: `AdviceQueryCache` and `AdviceResultCache` skip, so the read reaches the database and its result is not cached. |
| `IgnoreCacheEviction` | On `QueryOptions` or `MutationOptions`: suppress this repository enlistment's generation publication when its current unit commits. |

```csharp
using System.Linq;
using Schemata.Entity.Repository;

var fresh = await repository.FirstOrDefaultAsync<Book>(
    q => q.Where(b => b.Uid == id), ct, new QueryOptions(IgnoreCache: true));
```

A query can suppress eviction only while already enlisted. A standalone write records suppression
after it enlists, including when it opens an implicit unit. Suppression does not affect other
repositories joined to the same unit.

## Commit-time eviction

A successful database commit triggers generation publication for each enlistment that staged a
write, unless eviction was suppressed. See [commit-time eviction](../entity/query-cache.md#commit-time-eviction)
for ordering and the non-atomic database/cache boundary.

## Open write units of work

Every active enlistment bypasses shared cache reads and fills from the moment it enlists,
including a repository with no local writes. See [provider visibility](../entity/query-cache.md#commit-time-eviction)
for what those database queries can read.

## See also

- [entity/query-cache.md](../entity/query-cache.md) — full advisor reference, generations, and cache key generation
- [caching/overview.md](../caching/overview.md) — `ICacheProvider` contract and provider selection
- [unit-of-work.md](unit-of-work.md) — the committed pipeline that drives eviction
