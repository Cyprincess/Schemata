# Query cache

`Schemata.Entity.Cache` caches repository scalar results as JSON in `ICacheProvider` and invalidates
them after committed writes. It covers `FirstOrDefaultAsync`, `SingleOrDefaultAsync`, `AnyAsync`,
`CountAsync`, and `LongCountAsync`. `ListAsync` streams rows without scalar query/result advisors;
count estimates and original-state reads also bypass this cache.

## Where the code lives

| Item                          | Path                                                                          |
| ----------------------------- | ----------------------------------------------------------------------------- |
| `AdviceQueryCache<,,>`        | `src/Schemata.Entity.Cache/Advisors/AdviceQueryCache.cs`                      |
| `AdviceResultCache<,,>`       | `src/Schemata.Entity.Cache/Advisors/AdviceResultCache.cs`                     |
| `AdviceCommittedEvictCache<>` | `src/Schemata.Entity.Cache/Advisors/AdviceCommittedEvictCache.cs`             |
| `CacheGeneration<TEntity>`    | `src/Schemata.Entity.Cache/CacheGeneration.cs`                                |
| `Stringizing`                 | `src/Schemata.Entity.Cache/Stringizing.cs`                                    |
| Result key composition | `src/Schemata.Entity.Cache/Extensions/QueryContextExtensions.cs` |
| Provider identity hashing | `src/Schemata.Entity.Repository/QueryCacheKey.cs` |
| `SchemataQueryCacheOptions`   | `src/Schemata.Entity.Cache/SchemataQueryCacheOptions.cs`                      |
| `UseQueryCache` extension     | `src/Schemata.Entity.Cache/Extensions/SchemataRepositoryBuilderExtensions.cs` |

## The cache advisors

### AdviceQueryCache

**Interface:** `IRepositoryQueryAdvisor<TEntity, TResult, T>`
**Order:** 100,000,000 (`SchemataConstants.Orders.Base`)

Runs before the query executes against the database. On a hit, sets `context.Result` and returns
`AdviseResult.Handle` to skip database execution and the result advisors.

**Steps:**

1. If `context.Options.IgnoreCache` is set, or `context.HasOpenWriteUnitOfWork` is set,
   returns `Continue`. Every active implicit or explicitly joined unit of work bypasses shared
   reads, including a repository that joined before performing any local writes.
2. Calls `context.ToCacheKey()` to derive the cache key from the query expression. If the key is null or whitespace, returns `Continue`.
3. Reads the entity-and-source generation from `ICacheProvider`. If absent, it attempts to add a
   fresh random token and reads back the stored token. If still absent, it returns `Continue`.
4. Reads the versioned result key. On a hit, sets `context.Result` and returns `Handle`. On a miss
   or a JSON null result, records the generation-bound key against this `QueryContext` for the
   result advisor and returns `Continue`.

### AdviceResultCache

**Interface:** `IRepositoryResultAdvisor<TEntity, TResult, T>`
**Order:** 100,000,000 (`SchemataConstants.Orders.Base`)

Runs after the query executes and `context.Result` is populated. Stores the result under the generation captured before database execution.

**Steps:**

1. If `context.Options.IgnoreCache` is set, or `context.HasOpenWriteUnitOfWork` is set,
   returns `Continue` — uncommitted results are never written to the cache.
2. If `context.Result` is null, returns `Continue`.
3. Uses the snapshot captured by the query advisor. If this context has no snapshot, skips the fill; reading the current generation here could publish old data into a post-commit generation.
4. Serializes `context.Result` via `JsonSerializer.SerializeToUtf8Bytes` and calls `ICacheProvider.SetAsync` with `AbsoluteExpirationRelativeToNow = SchemataQueryCacheOptions.Ttl` (default 5 minutes).
5. Returns `Continue`.

Single entities, aggregate queries (`AnyAsync`, `CountAsync`, `LongCountAsync`), and projections all share their root entity type's generation.

### AdviceCommittedEvictCache

**Interface:** `IRepositoryCommittedAdvisor<TEntity>`
**Order:** 900,000,000 (`SchemataConstants.Orders.Max`)

Runs after a standalone repository commit or unit-of-work commit succeeds, once per committing
repository enlistment that staged at least one write. The notification is type-level — it carries
no entity snapshot, so a commit with no writes never runs it.

**Steps:**

1. If the commit carries `IgnoreCacheEviction`, returns `Continue`.
2. Publishes a fresh random generation token with `ICacheProvider.SetAsync`, with no expiration.
3. Returns `Continue`.

## Entity-type generations

`CacheGeneration<TEntity>` hashes the `generation` discriminator and the assembly-qualified entity
type, adding the `IRepositorySource.SourceKey` when the repository identifies a source. A repository
without a source contract uses the entity-only generation; a source contract that returns a blank
identity disables both caching and eviction for that repository. Result keys include the
generation key, its captured token and the expression-derived key. All use the selected cache
outlet's namespace.

The generation is captured before database execution. A pre-commit query can fill its old
generation after a commit, but later queries that read the new generation cannot select that
result. Adding a row invalidates counts and projections as well as entity reads for the same
root type, source and outlet.

Each initialization or invalidation publishes a unique token only once. Concurrent invalidations can abandon freshly cached results and cause additional misses, but cannot restore an old generation. Initialization uses `TryAddAsync` followed by a read of the stored token. Database execution starts after the query captures the stored token.

Generation metadata stays unexpired. Losing or removing it causes a fresh random token to be created, never a reusable default. Result entries have a bounded absolute lifetime, so abandoned generations age out even under repeated access.

## Cache key generation

Cache keys combine provider command identity with the query's structural identity:

1. The repository implements `IQueryCacheKeyProvider`. EF Core translates the query with
   `CreateDbCommand`; LinqToDB uses `ToSqlQuery` with parameter inlining disabled. The key includes
   the provider, data-source identity, SQL, and ordered parameter names, database types, and values.
2. `QueryCacheKey.Create` encodes supported scalar and scalar-array values with type and length
   boundaries, then hashes the material with SHA-256 over its exact UTF-16 code units, so distinct
   strings that differ only in unpaired surrogates produce distinct keys. Connection strings and
   parameter values stay out of the returned key. Unsupported parameter values disable caching
   for that query.
3. `Stringizing.ToStructure` adds the LINQ structure, including client projection member/method
   identities and captured field values. Partial evaluation preserves calls, property reads,
   constructors, user operators, and byref-like expressions. One provider root is represented by
   an opaque marker alongside the provider key; additional extension nodes and unsupported shapes
   disable caching rather than using a debug-string fallback.
4. `QueryContext.Operation` distinguishes `FirstOrDefault`, `SingleOrDefault`, `Any`, `Count`, and
   `LongCount`. The result type is included, so a cached first result cannot bypass a later
   single-result cardinality check.
5. The combined identity is hashed through `ToCacheKey` and paired with the root entity generation.

Repositories without `IQueryCacheKeyProvider`, non-relational EF providers, and ephemeral SQLite
connections bypass both cache reads and fills. File-backed relational queries retain caching.
Applications whose connection session or interceptors change query meaning independently of the
captured identity must suppress caching for those operations. Cross-entity invalidation retains
the root-entity limitation described below.

## Commit-time eviction

Eviction runs after the database commit succeeds. Once the generation write completes, later queries cannot select entries from an earlier generation, including entries filled late by pre-commit readers. A query already in flight may still return the data it read before that boundary.

If the transaction rolls back, committed advisors do not run. The cache retains the pre-mutation entries until TTL expires.

`RepositoryBase<TEntity>.HasOpenWriteUnitOfWork` follows active enlistment in `_writeUnitOfWork`
and repository completion/disposal. Both cache advisors read this same lifecycle state; the
per-call write sequence only determines mutation results and type-level commit notifications.
An explicitly joined read-only repository therefore bypasses cached results produced outside
the transaction and cannot fill the shared generation with its transaction's rows.

All repository type-level commit sinks run in `CommitOrders.Repository`, before resource and
domain callbacks. A callback using a fresh repository runs after generation publication was
attempted. See [Reopening after commit](../repository/unit-of-work.md#reopening-after-commit)
for reuse of enlisted repositories.

Cache bypass preserves each provider's query behavior. LinqToDB executes repository writes in
its open SQL transaction, so another repository joined to that context can query those writes.
EF Core stages changes in its shared change tracker until the commit-time `SaveChangesAsync`.
Scalar SQL queries and projections before that save read database values; tracking queries may
return tracked instances. Queries never trigger a framework save. A consumer that explicitly
opens a SQL transaction and saves the shared `IUnitOfWork<TContext>.Context` can query those
flushed transaction values through any enlisted repository, with cache reads and fills still
bypassed. That consumer owns completion of its explicitly opened SQL transaction.

## Extension points

See [repository caching](../repository/caching.md) to activate the advisors, set the result TTL,
and select per-operation bypass rules. Implement `IQueryCacheKeyProvider` for a custom
repository that can supply a safe, stable identity for its command and backing source.

## Caveats

- Rollback skips invalidation because the database changes were not committed.
- Invalidation covers the query's root entity type. Queries depending on changes to other entity types need application-managed cache suppression or another invalidation policy.
- Processes must share the same provider backing store and consistent key reads/writes for cross-process invalidation. Process-local caches remain independent.
- Cache and database commits are not atomic together. A crash or cache failure between database commit and generation publication can leave old entries selectable until their absolute TTL expires. Generation publication failures propagate to the caller.

## See also

- [caching/overview.md](../caching/overview.md) — `ICacheProvider` contract and provider selection
- [repository/caching.md](../repository/caching.md) — `UseQueryCache()` registration and options
- [repository/unit-of-work.md](../repository/unit-of-work.md) — the committed pipeline that drives eviction
