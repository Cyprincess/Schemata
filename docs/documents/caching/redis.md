# Redis cache provider

`RedisCacheBackend` implements `ICacheBackend` over Redis through StackExchange.Redis. `AddRedisCache()` selects it behind the shared `ICacheProvider` outlet. Processes that use the same Redis database and normalized keys share state.

## Where the code lives

| Item | Path |
| --- | --- |
| Key framing, expiration and commands | `src/Schemata.Caching.Redis/RedisCacheBackend.cs` |
| Physical key prefixes | `src/Schemata.Caching.Redis/RedisConstants.cs` |
| Backend selection | `src/Schemata.Caching.Redis/Extensions/RedisCacheExtensions.cs` |

## Key framing and cluster placement

The backend receives the logical key after outlet normalization. It stores a value or set under `__data__:` and, when sliding expiration is configured, its expiration metadata under `__meta__:`. The two physical namespaces are disjoint. Use separate logical keys for a value and a set.

- A nonempty key without braces uses the key itself as a hash tag: `entry:42` becomes `__data__:{entry:42}` and `__meta__:{entry:42}`.
- For an empty key or any key containing `{` or `}`, the backend generates a tag from the first 16 bytes of SHA-256 over the UTF-8 key. It appends `:` and the original key after the closing brace. The original text therefore remains part of the physical key even if two tags match.

Each pair uses the same nonempty tag. The [Redis Cluster specification](https://redis.io/docs/latest/operate/oss_and_stack/reference/cluster-spec/#hash-tags) hashes the text inside the first qualifying brace pair, so two-key scripts and deletion stay in a single slot. The backend owns this placement; callers do not add their own cluster tags.

## Operations and expiration

Conditional insert, replacement and removal use Lua scripts with the comparison and update in one server-side execution. Replacement and removal compare the stored bytes. Collection operations use Redis Sets. Removing members processes up to 512 member arguments per `SREM` within one script and removes the metadata if the set becomes empty. Clear and unconditional remove delete both keys.

Writes choose the earlier of the absolute and relative absolute deadlines when both are present, then cap the initial TTL at the sliding interval if configured. Only sliding entries need a companion key. Its metadata stores the sliding interval and, when present, the absolute deadline. Reads and explicit refresh run the sliding refresh in the same script as the value lookup or membership operation, using the backend clock and capping refresh at the remaining deadline. Absolute-only hits do not extend the TTL.

## Registration

```csharp
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect("localhost:6379"));
services.AddRedisCache();
```

The backend uses `IConnectionMultiplexer.GetDatabase()` to select the configured default database. Choose the backend and logical namespace through the [cache outlet](overview.md#registration).

## Caveats

- Sliding entries consume up to two physical keys each. Keep both namespaces available under your Redis eviction policy.
- Cache publication and database commit are separate. See [query cache](../entity/query-cache.md#commit-time-eviction) for the effect of a publication failure after a database write.

## See also

- [Caching overview](overview.md)
- [Distributed cache recipe](../../cookbook/distributed-cache.md)
