# Repository providers

A provider is the concrete `RepositoryBase<TEntity>` implementation that translates the repository
abstraction into database operations. Schemata ships two: one over Entity Framework Core and one over
LinqToDB. Both implement `IRepository<TEntity>` and run the same advisor pipelines, so application code
stays provider-agnostic.

## Where the code lives

| Item                                   | Path                                                                       |
| -------------------------------------- | -------------------------------------------------------------------------- |
| `EfCoreRepository<TContext,TEntity>`   | `src/Schemata.Entity.EntityFrameworkCore/EfCoreRepository.cs`              |
| `EfCoreUnitOfWork<TContext>`           | `src/Schemata.Entity.EntityFrameworkCore/EfCoreUnitOfWork.cs`              |
| `LinqToDbRepository<TContext,TEntity>` | `src/Schemata.Entity.LinqToDB/LinqToDbRepository.cs`                       |
| `LinqToDbUnitOfWork<TContext>`         | `src/Schemata.Entity.LinqToDB/LinqToDbUnitOfWork.cs`                       |
| `AddRepository` extension              | `src/Schemata.Entity.Repository/Extensions/ServiceCollectionExtensions.cs` |
| EF Core source registration | `src/Schemata.Entity.EntityFrameworkCore/EfCoreRepositoryBuilderExtensions.cs` |
| LinqToDB source registration | `src/Schemata.Entity.LinqToDB/LinqToDbRepositoryBuilderExtensions.cs` |
| Binding identity | `src/Schemata.Entity.Repository/RepositoryBinding.cs` |
| Predicate preparation | `src/Schemata.Entity.Repository/IExpressionPredicateProvider.cs`, `src/Schemata.Entity.Repository/RelationalPredicate.cs` |

## Registration

Registration is two steps: register the repository for one entity with the closed-generic
`AddRepository`, then configure the underlying data library.

For EF Core with SQLite:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseEntityFrameworkCore<AppDbContext>((_, options) => options.UseSqlite(connectionString));
```

Or choose LinqToDB with an application-defined `AppDataConnection`:

```csharp
using LinqToDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.LinqToDB;

services.AddRepository<Student, LinqToDbRepository<AppDataConnection, Student>>()
        .UseLinqToDb<AppDataConnection>((_, options) => options.UseSQLite(connectionString));
```

`AddRepository<TEntity, TImplementation>()` is the only registration overload: call it once per
entity type. It registers the repository as a transient `IRepository<TEntity>` and all built-in
advisors with `TryAddEnumerable`.

### Source bindings

`AddRepositorySource<TContext>(configure)` is available on `IServiceCollection` and
`IRepositorySourceBuilder` for both providers. It registers the native factory and its typed unit
of work in the target collection, using scoped factory/options by default. The builder overload
also records that the context type's source is configured.

A repository and its unit of work must agree on provider, context type, source identity and
binding. Using the same physical database does not make different bindings compatible.
`AttachContext` checks compatibility before replacing an existing owned context.
Source identities also separate query cache invalidation across configured sources.

## Entity Framework Core provider

`EfCoreRepository<TContext, TEntity>` extends `RepositoryBase<TEntity>` where `TContext : DbContext`.
A repository creates its context from `IDbContextFactory<TContext>` and owns it until it enlists.
`UseEntityFrameworkCore<TContext>(configure)` registers the native context factory with a
singleton lifetime by default.

### Query methods

`ListAsync`, `FirstOrDefaultAsync`, `SingleOrDefaultAsync`, `AnyAsync`, `CountAsync`, and
`LongCountAsync` call `BuildQueryAsync`, which creates a `QueryContainer` from `AsQueryable()`, runs the
build-query advisors, and applies the caller's predicate. When a build-query advisor returns `Block`,
the query is replaced with `q.Where(_ => false)` so it returns no rows. Scalar methods then run the
query advisor (cache-hit short-circuit), execute, and run the result advisor (cache store).

### Count estimates

`EstimateCountAsync` returns `null` until an `IEfCoreCountEstimator<TContext>` is registered. Opt in once
per context using the repository builder; this applies to all repositories using that context type.

The example assumes application-defined `Student` and `AppDbContext` types, an `IServiceCollection`
named `services`, a SQL Server connection string, and the corresponding EF database-provider package.

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Estimation;

services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseEntityFrameworkCore<AppDbContext>((sp, options) => options.UseSqlServer(connectionString))
        .WithCountEstimates<AppDbContext>(QueryEstimateProvider.SqlServer);
```

The other choices are `QueryEstimateProvider.PostgreSql` and `QueryEstimateProvider.MySql`. The selected
dialect must match the EF provider; SQLite and unmatched providers return `null`. The built-in estimator
accepts mapped entity-root queries with supported filters, ordering, and tracking options. Projections,
paging, grouping, distinct/set operations, explicit includes, raw-SQL roots, `IgnoreQueryFilters`, and
unknown query extensions return `null`. Auto-includes are excluded from the estimate's constant projection.
Translation failures for otherwise supported queries propagate.

The estimator runs after repository build-query advisors and retains EF query filters. It translates
with `CreateDbCommand`, then executes the actual plan SQL through EF's relational command reader
pipeline, preserving typed parameters, the current transaction and timeout. `DbCommandInterceptor`
reader callbacks can inspect, rewrite or reject the command. SQL Server SHOWPLAN ON/OFF uses the
nonquery pipeline; restoration runs independently of request cancellation, and restoration failure
closes the connection and propagates. Interceptors must recognize the actual EXPLAIN/SHOWPLAN SQL,
not assume it is the original SELECT. A connection opened by the estimator is closed on completion.
Use each context serially. The executor is in `src/Schemata.Entity.EntityFrameworkCore/EfCoreEstimateCommand.cs`.

For application-specific visibility or unsupported query shapes, register an implementation of
`Schemata.Entity.EntityFrameworkCore.IEfCoreCountEstimator<TContext>` in DI instead. Its method is
`ValueTask<long?> EstimateAsync<TResult>(TContext context, IQueryable<TResult> query, CancellationToken ct)`.
The context remains repository-owned; custom estimators must preserve query visibility, return `null`
when unsupported, and propagate cancellation and failures. The built-in registration uses `TryAddScoped`,
so an existing custom registration is preserved.

### Mutation methods

`AddAsync` runs the add advisors, then calls `Context.AddAsync(entity)`. `UpdateAsync` runs the
update advisors and — when the entity is concurrency-controlled — records the caller-supplied
`Timestamp` as the original value guarding the write, without minting a new stamp: an already
tracked (non-`Added`) instance keeps its tracker entry with `OriginalValue` set to the incoming
stamp, and a detached instance attaches through `Context.Update`, which captures the incoming
values as the original-value baseline. `RemoveAsync` runs the remove advisors, then calls
`Context.Remove(entity)`. Each write enlists before staging provider changes when the repository
is not already enlisted. Advisors can run queries before that point. The staged changes reach
the database when commit flushes the change tracker.

### Staging and the concurrency baseline

Staging never rotates the stamp. The unit of work mints the next `Timestamp` on every `Modified`
concurrency-controlled entry immediately before `SaveChangesAsync`, so a caller-supplied stale
`Timestamp` aborts the commit with `AbortedException` and repeated updates of one tracked instance
share one rotation at the commit boundary. When the save fails, the unit restores each rotated
stamp to its pre-rotation current value before any eligible rollback sinks run. A successful repository-owned commit permits another
write; that next write enlists a fresh unit-of-work context using the instance's committed token.

### Commit

A standalone `CommitAsync` flushes the implicit unit of work, which calls `SaveChangesAsync` and then
dispatches `IRepositoryCommittedAdvisor<TEntity>`. A `DbUpdateConcurrencyException` from the guarded
update is normalized to `AbortedException`. A unique-constraint violation surfaced by the provider
(SQLite 1555/2067, SQL Server 2601/2627, PostgreSQL `23505`, MySQL 1062 — recognized through
`DatabaseErrorClassifier.IsUniqueConstraintViolation`) is normalized to `AlreadyExistsException`
carrying the entity type and, when the offending entry implements `ICanonicalName`, its canonical
name when the provider supplies the offending entry. For repositories joined with `Begin()` or
`Join()`, the caller commits through the shared unit, which flushes every enlisted repository's
changes with one `SaveChangesAsync`.

## LinqToDB provider

`LinqToDbRepository<TContext, TEntity>` extends `RepositoryBase<TEntity>` where
`TContext : DataConnection`. A repository creates its connection from a registered `Func<TContext>` and
owns it until enlistment. `UseLinqToDb` registers that factory per scope, so the connection
implementation's constructor dependencies resolve from the calling scope; every invocation creates a
fresh connection. `UseLinqToDb` composes a private metadata mapping schema per registered
`DataOptions`, preserving application mappings at higher precedence and leaving `MappingSchema.Default` unchanged. The reader
translates `System.ComponentModel.DataAnnotations.Schema` attributes and Schemata's class-level
`[PrimaryKey]` (`Schemata.Abstractions.Entities`) into LinqToDB mapping attributes so a single set of
annotations keys both providers. `[Index]` is parsed but not emitted — LinqToDB mapping has no index
concept, so create indexes through the application's schema-management path. Property discovery
mirrors EF Core model defaults: a property maps when it has a public instance getter, a setter
(private is sufficient), and no index parameters. Explicit interface implementations, private getters,
and read-only properties are excluded unless `[Column]`, class-level `[PrimaryKey]` membership, or
`[DatabaseGenerated(Identity)]` marks the member as an intended column.

### Table name resolution

Resolved in the constructor: the `[Table]` attribute name when present, otherwise the entity type name
pluralized through Humanizer.

### Mutation methods

LinqToDB executes mutations immediately inside the open transaction. `AddAsync` runs the add
advisors, enlists the repository if needed, then calls `InsertAsync`. `AddRangeAsync` runs the add advisors per entity and
persists the survivors with one bulk-copy round trip. `UpdateAsync` runs the update advisors, then calls
`UpdateOptimisticWithRefreshAsync` for concurrency-controlled entities and `UpdateAsync` otherwise.
The guarded update regenerates the token inside the UPDATE statement and writes the regenerated value
back onto the entity, so the instance's token equals the value this update wrote; a zero-row result
raises `AbortedException`. `RemoveAsync` runs the remove advisors, then `DeleteOptimisticAsync` for
concurrency-controlled entities — the delete predicates on the primary key and the instance's token,
and a zero-row result raises `AbortedException` — or `DeleteAsync` otherwise.

Because writes execute immediately, a query later in the same transaction observes the repository's own
uncommitted writes — read-your-own-writes. The transaction opens lazily on the first access of the unit
of work's `Context`.

### Commit

`CommitAsync` commits the transaction and dispatches committed advisors. A unique-constraint violation
recognized by `DatabaseErrorClassifier.IsUniqueConstraintViolation` is normalized to a bare
`AlreadyExistsException` without a canonical name. A commit exception leaves the outcome unknown:
the unit attempts rollback and disposal but invokes neither committed nor rollback sinks. Cleanup
exceptions follow the original commit exception in the aggregate. After a successful commit, sinks
run before transaction disposal; failures at either step leave the commit durable.

### EstimateCountAsync

`LinqToDbRepository` estimates the query after build-query advisors using native parameter binding.
Supported plan backends are:

| Backend | Plan and result cardinality |
| --- | --- |
| PostgreSQL | `EXPLAIN (FORMAT JSON)`, root `Plan Rows`. |
| MySQL | `EXPLAIN FORMAT=JSON`, `rows_produced_per_join` for a table or final nested-loop table, including ordering wrappers. |
| SQL Server | `SET SHOWPLAN_XML ON`, root result `RelOp.EstimateRows`, then `SET SHOWPLAN_XML OFF`. |

These commands request optimizer estimates; they use neither `ANALYZE` nor an exact count. MySQL shapes
with grouping, distinct, windowing, set operations, semi/anti joins, or LINQ pagination return `null`.
SQL Server requires a connection that stays open across SHOWPLAN commands; `CloseAfterUse` contexts
return `null`. Restoration runs even after cancellation or query failure. A restoration failure closes
the connection and propagates the error. Concurrent use of that connection is unsupported.

SQLite reads the first cardinality integer in `sqlite_stat1` only for a full-table identity query.
Filters, ordering, paging, projections, query-filter mappings, inheritance mappings, calculated members,
and non-default schema/database mappings are unsupported. Missing statistics return `null`.
MariaDB and unrecognized providers also return `null`.

Both repository providers share plan parsing in
`src/Schemata.Entity.Repository/Estimation/QueryPlanEstimate.cs`. Well-formed unsupported plans return
`null`; malformed plan data and invalid cardinalities fail explicitly. Database errors and cancellation
propagate, and neither provider falls back to `CountAsync` or `LongCountAsync`.

## Predicate preparation

The optional `IExpressionPredicateProvider<TEntity>` capability belongs to the active repository.
`Prepare<T>(predicate, projection)` checks the predicate against the mapping and dialect of that
repository and attempts native translation without reading rows. Omit the projection for a predicate
on `TEntity`; otherwise supply the projection used by the query. Execute the returned predicate,
which may contain explicit null checks. A `null` result means the provider could not establish
equivalence. General `IRepository<TEntity>` implementations do not expose this capability by default.

The built-in providers admit mapped scalar comparisons only where the store representation preserves
the CLR comparison. They check native integer and Boolean storage, and require exact native types
for `Guid` and full timestamp precision for `DateTime` and `DateTimeOffset`. SQL Server `decimal`
equality requires mapped precision from 1 to 28 and scale from 0 to that precision. Two columns
must have matching facets; a literal must fit the column's range and scale without rounding.
Mapped string null tests can be prepared. EF Core also prepares
ordinal equality and inequality for unconverted SQLite `TEXT` with the mapped `BINARY` collation
(the SQLite default). LINQ to DB applies `COLLATE BINARY` explicitly for supported SQLite text
mappings, overriding column collations such as `NOCASE`. Case, trailing spaces, and nulls remain
distinct as in CLR equality. LINQ to DB requires direct assignment of stored text on materialization.
It declines SQLite text mappings with read conversions, constructor-bound values, or custom
materialization that could change the comparison. Unproved string mappings, pattern predicates,
converted columns, and predicates using custom operators stay unprepared.

`PrepareCollectionMember(collection, value)` prepares ordinal string membership for a directly mapped
JSON collection. Both bridges support SQLite JSON text columns using their Schemata JSON converter.
The prepared predicate binds the value as a parameter, compares individual decoded text elements, and
can be combined with other filters before paging. A different mapping or an unsupported dialect
returns `null`.

A custom repository can implement the capability and return the expression it can execute with
equivalent selection. See [Pushdown and residual evaluation](../expressions/pushdown.md) for how
consumers handle a rejection.

## Query cache keys

Both providers implement `IQueryCacheKeyProvider`. `GetQueryCacheKey` derives the key from the command
the provider would execute — `CreateDbCommand` for EF Core, `ToSqlQuery(InlineParameters: false)` for
LinqToDB — together with the data source identity and the ordered typed parameters, composed through
`QueryCacheKey.Create`, which hashes internally so connection identity, command text, and parameter
values never survive into the key. EF Core hashes the full connection string next to the connection
type, `DataSource`, and `Database`; LinqToDB hashes the full connection string. SQLite in-memory
lifetimes (`Mode=Memory`, `Data Source=:memory:`, empty data source) and EF Core non-relational
providers return `null`, which disables caching for the query. Translated query filters and
parameters participate in the identity. `DbCommandInterceptor` callbacks do not run while an EF
key is built: applications must pass `QueryOptions(IgnoreCache: true)` when session state or interceptors change query
meaning outside that identity. The query cache adds projection structure and terminal operation.

## Provider comparison

| Aspect                             | EF Core                                             | LinqToDB                                              |
| ---------------------------------- | --------------------------------------------------- | ----------------------------------------------------- |
| Context type                       | `DbContext`                                         | `DataConnection`                                      |
| Change tracking                    | Full EF Core tracker                                | None                                                  |
| Write execution                    | Buffered in the tracker, flushed at commit          | Immediate, inside the open transaction                |
| Scalar SQL reads before commit     | Read database values until save; tracking queries may return tracked instances | Read transaction-local writes |
| `UpdateAsync`                      | Caller stamp becomes the original value; the unit of work rotates at commit | `UpdateOptimisticWithRefreshAsync` or `UpdateAsync` |
| Concurrency on update              | `DbUpdateConcurrencyException` → `AbortedException` | zero-row guarded update → `AbortedException`          |
| Concurrency on delete              | guarded delete at commit → `AbortedException`       | zero-row `DeleteOptimisticAsync` → `AbortedException` |
| Unique-constraint violation        | `AlreadyExistsException` with type + canonical name | immediate writes: `AlreadyExistsException` with type + canonical name (bulk copy: type only); commit: bare |
| `EstimateCountAsync`               | opt-in plan estimate or custom estimator; otherwise `null` | per-backend plan/statistics estimate or `null` |

## Extension points

To add a provider, inherit from `RepositoryBase<TEntity>` and implement its abstract members
(`AsQueryable`, `AddAsync`, `UpdateAsync`, `RemoveAsync`, `CreateUnitOfWork`, `AttachContext`,
`DisposeContext`, and the query executors). Satisfying `IRepository<TEntity>` also
satisfies the non-generic `IRepository` surface that infrastructure code depends on.

Override `RepositoryBase<TEntity>.AsDetachedQuery<TResult>(IQueryable<TResult> query)` if the
provider tracks materialized entities. Return a query that preserves selection and projection
while materializing without tracking. The base implementation returns the query unchanged,
which suits providers without a tracker, including LinqToDB. EF Core applies `AsNoTracking()`
to an outer projection so the hook also accepts value-type projections.

`AdviceQueryCache` uses the hook before executing a cacheable miss. This keeps a shared cache fill
from publishing a stale tracked instance. A cache hit returns the cached result without executing
the query; a read that bypasses the cache does not use this hook through the cache advisor.
Infrastructure can also opt in for standalone snapshots: the repository-backed Scheduling store
uses it for execution lookups outside a unit of work, with the query cache disabled. The store
leaves joined lookups on the normal transaction path. The hook does not change ordinary repository
reads, open a separate transaction, or select a different data source.

## Caveats

- **EF Core stages with the caller's stamp.** Restaging the same tracked instance uses its current
  caller-supplied stamp as the baseline. The unit rotates the token once at commit, not on each
  staging call.
- **Rollback does not restore instance state.** EF Core restores the pre-rotation concurrency
  stamp on a failed save; it does not revert the entity's other properties. Reload after a failed
  transaction. See [Reopening after commit](unit-of-work.md#reopening-after-commit) for repository
  reuse rules.
- **Uncommitted-read visibility differs** — EF Core buffers writes until commit; LinqToDB executes them
  immediately. Provider-agnostic code must not depend on reading its own uncommitted writes through the
  EF Core provider.
- **LinqToDB mapping is local to registered options.** Repeated registration retains the existing
  options singleton; independent registrations compose their own Schemata metadata reader.
- **Translated uniqueness errors retain their provider exception internally.** `InnerException`
  is available for diagnostics; public error envelopes contain only the classified resource details.

## See also

- [overview.md](overview.md) — `IRepository<TEntity>` API and per-operation options
- [unit-of-work.md](unit-of-work.md) — enlistment and committed advisors
- [entity/traits.md](../entity/traits.md) — `IConcurrency` and provider-level enforcement
