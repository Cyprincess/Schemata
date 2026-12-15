# Distributed cache

## What you'll build

Two Student API processes that share cached scalar queries and observe one another's committed invalidations.

## Prerequisites

- Complete [Query caching](../guides/query-caching.md) with the Student API and file-backed SQLite.
- Use the same absolute SQLite database path in both processes. Start Redis and add `Schemata.Caching.Redis` to the project.

## Step 1: Select Redis

Replace `AddMemoryCacheProvider()` in the service configuration. Keep the EF Core registration and `UseQueryCache()`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect("localhost:6379"));
services.AddRedisCache();
```

Both processes need the same Redis database and normalized keys. Use the same build and query configuration on both, and set `Ttl` on `UseQueryCache` to a duration long enough for inspection.

## Step 2: Populate a shared result

Create a student and start a second process on a different HTTP port. In the examples below, `student_a` and `student_b` are the URLs of the same student on the two processes. Read the student from A, then read it from B within the TTL. Use EF Core command logging to distinguish a database query from a cache hit:

```shell
curl "$student_a"
curl "$student_b"
```

B should serve the cached entity without issuing a SELECT for that Get. A resource List is not a substitute for this check: the page rows are streamed from the database.

## Step 3: Verify cross-process invalidation

Update the student's age through B, then immediately read via A:

```shell
curl -X PATCH "$student_b" -H 'Content-Type: application/json' -d '{"age":23,"update_mask":"age"}'
curl "$student_a"
```

A should issue a SELECT and return age `23`. A successful commit publishes a new Student generation, so the previous result can remain physically stored until TTL but is no longer selected. Repeat the GET after the configured TTL to distinguish a hit from natural expiration.

## Common pitfalls

- An independent memory cache cannot receive another process's invalidation. Both processes must use the same Redis store and outlet namespace.
- A commit and its generation publication are separate operations. If publication fails after commit, stale entries may remain selectable until TTL. An exception alone does not justify retrying the mutation.
- Redis frames the data and sliding metadata keys into the same cluster slot. Use logical keys through the outlet and leave physical framing to the backend.

## See also

- [Caching overview](../documents/caching/overview.md)
- [Redis backend](../documents/caching/redis.md)
- [Query cache generations and keys](../documents/entity/query-cache.md)
