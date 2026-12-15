# Caching overview

`ICacheProvider` is the single cache contract. It combines byte-array reads, writes and removal with conditional operations (insert-if-absent, compare-and-replace, compare-and-remove) and set membership operations. Every framework provider implements the full contract; conditional operations are atomic across every client sharing the provider's backing state.

## Where the code lives

| Contract or implementation | Source |
| --- | --- |
| Cache contract and outlet | `src/Schemata.Caching.Skeleton/ICacheProvider.cs`, `src/Schemata.Caching.Skeleton/CacheProvider.cs` |
| Backend selection | `src/Schemata.Caching.Skeleton/CacheServiceCollectionExtensions.cs` |
| Memory implementation | `src/Schemata.Caching.Memory/MemoryCacheBackend.cs` |
| Redis implementation | `src/Schemata.Caching.Redis/RedisCacheBackend.cs` |

## Provider selection

| Provider | Package | Coordination scope |
| --- | --- | --- |
| `MemoryCacheBackend` | `Schemata.Caching.Memory` | One shared provider instance in one process |
| `RedisCacheBackend` | `Schemata.Caching.Redis` | Processes sharing the same Redis database and keys |

Query caching, resource idempotency, DPoP replay protection and cache-backed security token slots resolve the same `ICacheProvider` outlet, so their reads, conditional writes and collection mutations act on one backend state. An application's own `IDistributedCache` usage is independent of this contract.

## Registration

For one application process:

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddMemoryCacheProvider();
```

For application processes sharing Redis:

```csharp
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect("localhost:6379"));
services.AddRedisCache();
```

Both extensions call `AddCacheBackend`, which installs the backend under the keyed
`CacheServiceKeys.Backend` slot and exposes one unkeyed `ICacheProvider` outlet: a single
`CacheProvider` that applies the registered `ICacheKeyNormalizer` once per operation and delegates
to the backend. A later explicit selection replaces the earlier backend; repeating the same
selection keeps one singleton outlet. Third-party providers register through the same
`AddCacheBackend` overloads. Independent extra backends resolve only through their own explicit
keys and never enter the canonical outlet. Register a backend before resolving the outlet.

The default normalizer leaves keys unchanged. Resolving `CacheServiceKeys.Backend` directly
bypasses outlet normalization.

## Expiration and ownership

`CacheEntryOptions` exposes absolute expiration, relative absolute expiration and sliding expiration. Memory and Redis use the earliest absolute deadline when both absolute forms are supplied, and cap sliding refresh at that deadline.

Memory uses the platform `MemoryCache` for expiration. It copies byte arrays on storage and retrieval so caller mutation cannot bypass conditional writes. Synchronization covers plain mutations, conditional operations and set membership on the owned cache.

Memory stores a value or a set under one normalized key. Use different logical keys for the two
entry kinds, regardless of backend. Redis applies separate physical prefixes for data and sliding
metadata and gives the pair a shared cluster slot; see [Redis key framing](redis.md#key-framing-and-cluster-placement).

## Synchronous access

`ISynchronousCacheBackend` is the synchronous half of the backend contract: `Get`, `Set`,
`Refresh`, and `Remove` over a logical key with `CacheEntryOptions`. `MemoryCacheBackend`
implements it because its operations complete in process; `RedisCacheBackend` does not, because
every operation is network I/O.

`AddCacheBackend` exposes the asynchronous `ICacheProvider` outlet. It does not register a
separate `ISynchronousCacheBackend` service.

## Extension points

Use `AddCacheBackend` with a custom `ICacheBackend` when an application needs a different store.
Keep conditional comparisons and updates atomic across clients sharing the store. Use an
`ICacheKeyNormalizer` to give an application outlet its own key namespace.

## See also

- [Redis provider](redis.md)
- [Query cache](../entity/query-cache.md)
