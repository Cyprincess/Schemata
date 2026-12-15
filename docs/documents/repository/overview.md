# Repository overview

`IRepository<TEntity>` is the data-access abstraction in Schemata. It wraps a backing store (Entity
Framework Core, LinqToDB, or a custom provider) behind a uniform API and routes every read and write
through an advisor pipeline that handles timestamps, concurrency stamps, soft-delete, validation,
uniqueness, and canonical-name generation. A non-generic `IRepository` carries the entity-agnostic
surface — `AdviceContext`, `Begin`/`Join`/`CommitAsync` — so coordination
code that does not know `TEntity` depends on the non-generic interface; `IRepository<TEntity>`
extends it with typed CRUD members and the per-operation `QueryOptions`/`MutationOptions`
parameters.

## Where the code lives

| Item                                                         | Path                                                                       |
| ------------------------------------------------------------ | -------------------------------------------------------------------------- |
| `IRepository`, `IRepository<TEntity>`                        | `src/Schemata.Entity.Repository/IRepository.cs`                            |
| `RepositoryBase<TEntity>`                                    | `src/Schemata.Entity.Repository/RepositoryBase.cs`                         |
| `IUnitOfWork`, `IUnitOfWork<TContext>`                       | `src/Schemata.Entity.Repository/IUnitOfWork.cs`                            |
| `QueryContainer<TEntity>`, `QueryContext<TEntity,TResult,T>` | `src/Schemata.Entity.Repository/`                                          |
| Built-in advisors                                            | `src/Schemata.Entity.Repository/Advisors/`                                 |
| DI registration                                              | `src/Schemata.Entity.Repository/Extensions/ServiceCollectionExtensions.cs` |

## Query API

Query methods take a cancellation token and `QueryOptions`. Supply a query transform to the
terminal methods, or key values to a lookup.

| Methods | Result |
| --- | --- |
| `ListAsync<TResult>` | `IAsyncEnumerable<TResult>` |
| `FirstOrDefaultAsync<TResult>`, `SingleOrDefaultAsync<TResult>` | `ValueTask<TResult?>` |
| `AnyAsync<TResult>` | `ValueTask<bool>` |
| `CountAsync<TResult>`, `LongCountAsync<TResult>` | `ValueTask<int>` or `ValueTask<long>` |
| `EstimateCountAsync<TResult>` | `ValueTask<long?>` |
| `GetAsync`, `FindAsync` | `ValueTask<TEntity?>`, or `ValueTask<TResult?>` with an explicit result type |

The `predicate` is a query transformation, not a boolean expression, so a single lambda can chain
`Where`, `Select`, `OrderBy`, `Skip`, and `Take`:

```csharp
using System.Linq;

var page = repository.ListAsync<BookDto>(q =>
    q.Where(b => b.Price > 10)
     .OrderBy(b => b.Name)
     .Select(b => new BookDto(b.Uid, b.Name))
     .Skip(20)
     .Take(10));
```

When `predicate` is `null`, the query falls through to `OfType<TResult>()` on the advisor-processed
queryable. `GetAsync` reads the key properties off the supplied entity and delegates to `FindAsync`;
`FindAsync` builds a key equality predicate and routes through `SingleOrDefaultAsync`.

### EstimateCountAsync

`EstimateCountAsync` returns a nullable estimate of the scoped query's result count. The default
interface and base implementations return `null`. Unsupported providers or query shapes also return
`null`; callers that require exact totals must explicitly choose `CountAsync` or `LongCountAsync`.
Estimation never falls back to either exact-count method. Cancellation, database failures, and invalid
plan data propagate to the caller.

EF Core provides per-context opt-in through `WithCountEstimates<TContext>(QueryEstimateProvider)` or
a custom `IEfCoreCountEstimator<TContext>`. The built-in estimator executes parameterized plan reads
through EF reader interception and SHOWPLAN mode commands through nonquery interception. Policies
receive the actual plan SQL and may reject it. LinqToDB selects estimation by its registered provider.

The plan backends are PostgreSQL `EXPLAIN (FORMAT JSON)`, MySQL `EXPLAIN FORMAT=JSON`, and SQL Server
`SHOWPLAN_XML`. These request optimizer plans without executing the SELECT for a count. LinqToDB also
supports SQLite statistics for a restricted unfiltered table query and returns `null` for MariaDB or
unrecognized provider names. See [Repository Providers](providers.md) for activation, query-shape limits,
and connection requirements.

## Mutation API

```csharp
Task<MutationResult> AddAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);
Task AddRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default);
Task<MutationResult> UpdateAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);
Task<MutationResult> RemoveAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);
Task RemoveRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default);
Task CommitAsync(CancellationToken ct = default);
```

Each single-entity mutation runs its advisor pipeline before touching the backing store and returns a
`MutationResult`: `Applied` when this call staged or executed a write, `NoWrite` when an advisor
blocked or handled it without staging one. `Block` or `Handle` stops the pipeline and skips the
store operation. `AddRangeAsync` and `RemoveRangeAsync` fan out to per-entity calls so each entity
gets a full pipeline pass — except LinqToDB's `AddRangeAsync`, which runs the add advisors per
entity and then persists the survivors in a single bulk-copy round trip.

`CommitAsync` persists an implicit unit of work and reopens the repository when the call succeeds.
After `Begin()` or `Join()`, the caller commits through the unit of work and resolves fresh
repositories for later work. Committed sinks run in repository, resource and domain segments.
See [Unit of work](unit-of-work.md) for completion and retry semantics.

## Per-operation options

Queries take `QueryOptions` and mutations take `MutationOptions` on the call that needs the
override. Both apply to that one operation, so nested and parallel reads and writes never inherit
them. `IgnoreCacheEviction` is the exception: it records a commit-scoped request for the
repository's current unit of work instead of changing the operation itself, and both options
records declare it.

| Option                | Type               | Advisors bypassed                                                 |
| --------------------- | ------------------ | ----------------------------------------------------------------- |
| `IgnoreValidation`    | `MutationOptions`  | `AdviceAddValidation`, `AdviceUpdateValidation`                   |
| `IgnoreUniqueness`    | `MutationOptions`  | `AdviceAddUniqueness`                                             |
| `IgnoreSoftDelete`    | both               | query: `AdviceBuildQuerySoftDelete`; mutation: `AdviceAddSoftDelete`, `AdviceRemoveSoftDelete` |
| `IgnoreOwner`         | `QueryOptions`     | `AdviceBuildQueryOwner`                                           |
| `IgnoreCache`         | `QueryOptions`     | `AdviceQueryCache`, `AdviceResultCache`                           |
| `IgnoreCacheEviction` | both records       | `AdviceCommittedEvictCache` for the next commit                   |

```csharp
using System.Linq;
using Schemata.Entity.Repository;

var tombstone = await repository.FirstOrDefaultAsync<Book>(
    q => q.Where(b => b.Uid == id), ct, new QueryOptions(IgnoreSoftDelete: true));
```

## AdviceContext

Every repository instance exposes an `AdviceContext` bound to its `IServiceProvider` and passes
that context explicitly to its advisors. Queries and mutations carry their own payload and
options; advisors resolve scoped services through the supplied context.

## Registration

```csharp
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

services.AddMemoryCacheProvider();
services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseEntityFrameworkCore<AppDbContext>((sp, opts) => opts.UseSqlite(connectionString))
        .WithUnitOfWork<AppDbContext>()
        .UseOwner()
        .UseQueryCache(o => o.Ttl = TimeSpan.FromMinutes(10));
```

`AddRepository<TEntity, TImplementation>()` is the only registration overload: it registers the
closed-generic repository as a transient `IRepository<TEntity>`, registers all built-in advisors with
`TryAddEnumerable`, and returns a `SchemataRepositoryBuilder` for the provider and opt-in verbs shown
above. Call it once per entity type; multiple implementations can coexist. See
[providers.md](providers.md) for provider setup.

## Extension points

- Implement the relevant `IRepository*Advisor<TEntity>` interface and register it with
  `TryAddEnumerable`. Choose the order based on which advisors must run before or after it.
- **Custom provider** — inherit from `RepositoryBase<TEntity>` and implement its abstract members.
  Satisfying `IRepository<TEntity>` also satisfies the non-generic `IRepository` surface.

## Design rationale

The two-interface split lets infrastructure — unit-of-work coordination, cross-repository advisor
scopes — depend on `IRepository` without binding to a concrete entity type, while entity code uses
`IRepository<TEntity>` for compile-time-safe CRUD. The non-generic surface holds only what does not
need `TEntity`; typed operations stay on the generic interface.

## See also

- [mutation-pipeline.md](mutation-pipeline.md) — add/update/remove advisor chains
- [query-pipeline.md](query-pipeline.md) — build-query/query/result advisor chains
- [providers.md](providers.md) — EF Core and LinqToDB implementations
