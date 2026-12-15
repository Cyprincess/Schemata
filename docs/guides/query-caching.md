# Query caching

Cache single-student reads and invalidate them after committed writes. Start with the file-backed SQLite repository in [Getting Started](getting-started.md). The guide also works after [Unit of work](unit-of-work.md) or [Object mapping](object-mapping.md).

## Add the packages

```shell
dotnet add package --prerelease Schemata.Entity.Cache
dotnet add package --prerelease Schemata.Caching.Memory
```

## Register the cache

In `Program.cs`, add `services.AddMemoryCacheProvider()` and append `.UseQueryCache()` to the existing repository registration. Retain all other registrations, including the Student name advisor. With the imports from Getting Started, the repository portion becomes:

```csharp
services.AddMemoryCacheProvider();

services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
    .UseEntityFrameworkCore<AppDbContext>(
        (_, options) => options.UseSqlite("Data Source=app.db"))
    .UseQueryCache(options => options.Ttl = TimeSpan.FromMinutes(5));
```

If you already added `.WithUnitOfWork<AppDbContext>()`, keep it in the chain. `Ttl` is the absolute result lifetime; hits do not extend it. `ListAsync` streams rows directly, so a resource list request still queries for its page even if a separate exact count is cached.

## Bypass a read when needed

Pass `QueryOptions(IgnoreCache: true)` to skip the cache for one read, including its fill:

```csharp
using System.Linq;
using Schemata.Entity.Repository;

var student = await repository.FirstOrDefaultAsync<Student>(
    query => query.Where(row => row.Uid == id), ct,
    new QueryOptions(IgnoreCache: true));
```

Active enlistments always bypass the shared cache, even before any write. This applies to `Begin()`, `Join()` and the implicit unit opened by a standalone write. It changes where queries run, not what staged changes the provider can see. For visibility and reuse rules, see [commit-time eviction](../documents/entity/query-cache.md#commit-time-eviction).

## Verify

Start the application and create a student using the [Getting Started](getting-started.md#verify) steps. Set `student_url` to its instance URL. With EF Core command logging enabled, check that the first GET issues SQL and the identical second GET within the TTL skips it. Then patch the age and repeat the read:

```shell
curl "$student_url"
curl "$student_url"
curl -X PATCH "$student_url" -H 'Content-Type: application/json' -d '{"age":22,"update_mask":"age"}'
curl "$student_url"
```

The last GET should issue SQL and report age `22`: the patch's commit publishes a new Student generation. A single process uses its own memory cache. Switch to a shared backend before relying on invalidation across processes.

## Next steps

- [Distributed cache](../cookbook/distributed-cache.md): use Redis and verify invalidation across processes.

## See also

- [Query cache reference](../documents/entity/query-cache.md)
- [Repository cache options](../documents/repository/caching.md)
