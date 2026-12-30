# Unit of work

A unit of work coordinates multiple repository mutations within one database transaction.
`IUnitOfWork` provides commit and rollback; repositories enlist through `IRepository.Join`. A
repository that mutates without enlisting opens its own implicit unit of work, so a single
`repository.CommitAsync()` is transactional on its own.

## Where the code lives

| Item                                             | Path                                                                            |
| ------------------------------------------------ | ------------------------------------------------------------------------------- |
| `IUnitOfWork`, `IUnitOfWork<TContext>`           | `src/Schemata.Entity.Repository/IUnitOfWork.cs`                                 |
| Repository enlistment and reopen                  | `src/Schemata.Entity.Repository/RepositoryBase.cs` |
| EF Core completion                                | `src/Schemata.Entity.EntityFrameworkCore/EfCoreUnitOfWork.cs` |
| LinqToDB completion                               | `src/Schemata.Entity.LinqToDB/LinqToDbUnitOfWork.cs` |
| `MutationResult`                                 | `src/Schemata.Entity.Repository/MutationResult.cs`                              |
| `CommitOrders`                                   | `src/Schemata.Entity.Repository/CommitOrders.cs`                                |
| `IRepositoryCommittedAdvisor<TEntity>`           | `src/Schemata.Entity.Repository/Advisors/IRepositoryCommittedAdvisor.cs`        |
| `IResourceMutationCommittedAdvisor<TEntity>`     | `src/Schemata.Entity.Repository/Advisors/IResourceMutationCommittedAdvisor.cs`  |

## IUnitOfWork interface

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;

public interface IUnitOfWork : IAsyncDisposable, IDisposable
{
    void AddCommitSink(int order, Func<CancellationToken, Task> sink);
    void AddRollbackSink(Action reset);
    void AddSavePreparation(Action preparation);
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}

public interface IUnitOfWork<TContext> : IUnitOfWork
{
    TContext Context { get; }
}
```

| Member                     | Purpose                                                                                                                                              |
| -------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| `AddCommitSink`            | Registers an ordered callback that runs after the unit of work commits its transaction; enlisted repositories use it to dispatch committed advisors. |
| `AddRollbackSink`          | Registers a callback that runs after confirmed rollback or no-write failure, or when an open unit of work is disposed; enlisted repositories use it to reset write state. |
| `AddSavePreparation`       | Registers a scalar value projection on already-enlisted entities, applied when provider-generated write values are final. See [Save preparations](#save-preparations). |
| `CommitAsync`              | Persists the enlisted repositories' changes, commits the transaction, then runs the commit sinks in ascending order.                                  |
| `RollbackAsync`            | Rolls back the transaction and runs each enlisted rollback sink.                                                                                     |
| `Context`                  | The provider context (`DbContext` or `DataConnection`). LinqToDB starts its SQL transaction when it creates the unit's context. EF Core normally buffers until save; an explicit isolation request starts an EF relational transaction before the first query or write. |
| `Dispose` / `DisposeAsync` | Attempts provider rollback before publishing rollback sinks, then releases the transaction and context. A failed rollback retains unknown outcome evidence and propagates cleanup failures in occurrence order. |

Resource CRUD owners preserve an operation failure ahead of a disposal failure in
`AggregateException`. Failed rollback leaves reached dispatch evidence and its idempotency
reservation pending even if later connection teardown rolls back the database transaction.

Commit sinks are ordered: the unit of work keeps them sorted by `order` (equal orders keep
registration sequence) and runs every sink even when one fails, rethrowing the collected errors
afterwards (a single error directly, several as an `AggregateException`). `CommitOrders` reserves
the segments: `Repository` for type-level committed notifications, `Resource` for resource-mutation
callbacks (pending events, report schedule sync), `Domain` for sinks enlisted directly by domain
owners. The sink registrations are required members of the contract, so every compliant
`IUnitOfWork` implementation carries commit and rollback semantics.

A successful provider save or commit records committed completion before ordered commit sinks and
fallible cleanup. LinqToDB invokes the ordered commit sinks before disposing its transaction. A failure
after provider save or commit entry has an unknown outcome unless the provider supplies explicit
no-commit evidence. Unknown completion restores EF caller-visible concurrency stamps, suppresses
committed advisors and rollback sinks, and prevents disposal from publishing a rollback. EF
pre-save preparation failures, recognized EF unique violations, EF concurrency rejections, and
explicit successful rollbacks publish confirmed rollback evidence instead. For an implicit EF
save, a concurrency exception must identify rejected entries to establish no commit. An exception
from an acknowledgement after an implicit save can leave the write durable. LinqToDB treats an
exception from transaction commit as unknown even when a cleanup rollback returns successfully.

Exception aggregation preserves outcome evidence and cleanup order. A commit failure comes first,
followed by rollback-cleanup and disposal failures. After a successful commit, commit-sink failures
come before disposal failures. For an identified resource request, a failure after durable commit
or after reaching a persistence boundary with unknown outcome leaves the reservation pending.
Confirmed no-write, confirmed rollback, and failure before reaching the write boundary can release
it. See [Request identification](../resource/aip-interactions.md#create-update-and-delete).

A unit of work is one-shot. Start a new transaction with `Begin()` on a fresh repository, or
resolve the scoped `IUnitOfWork<TContext>` in a new DI scope. Resolving it twice in the same scope
returns the same unit. Different context types can coexist in one container.

## Starting and enlisting

Repository transaction entry points preserve commit ownership:

- `IRepository.Begin(isolationLevel = null)` creates a provider unit of work, enlists the calling repository, and
  returns it. The caller owns the returned unit of work: commit or roll it back explicitly, and
  dispose it. A requested isolation level is passed to the provider before the first query or
  write. EF Core's non-relational path rejects explicit isolation with `NotSupportedException`.
- `IRepository.Join(uow)` enlists another repository in the same unit of work. The repositories
  must have compatible provider, context type, source and tenant bindings. Use separate units
  for separate sources; `Join` does not provide distributed transactions.
- `IResourceMutation<TEntity>` accepts an optional unit of work: with one, the mutation joins and
  only stages; without one, the mutation begins, commits, and disposes its own transaction.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

public sealed class EnrollmentService(IRepository<Student> students, IRepository<Course> courses)
{
    public async Task EnrollAsync(Student student, Course course, CancellationToken ct)
    {
        await using var uow = students.Begin();
        courses.Join(uow);

        if (await students.AddAsync(student, ct) != MutationResult.Applied ||
            await courses.AddAsync(course, ct) != MutationResult.Applied)
        {
            throw new InvalidOperationException("The enrollment did not stage both writes.");
        }

        await uow.CommitAsync(ct);
    }
}
```

`Join` replaces the repository's owned context with the unit of work's context and registers the
repository's commit and rollback sinks through the required `AddCommitSink` / `AddRollbackSink`
members. While enlisted, `repository.CommitAsync()` throws
`InvalidOperationException` — commit through `uow.CommitAsync()`. `Join` also throws if the
repository already holds uncommitted work or is already enlisted; joining the same transaction twice
is idempotent.

`IUnitOfWork<TContext>` is typically registered scoped (via `.WithUnitOfWork<TContext>()`), so every
injection in one request resolves the same instance.

## Standalone commit

A repository that mutates without enlisting opens an implicit unit of work on the first write and
commits it through `repository.CommitAsync()`:

```csharp
await students.AddAsync(student, ct);
await students.CommitAsync(ct);
```

`CommitAsync` commits that implicit unit of work and reopens the repository, so the same instance
takes further writes — see [Reopening after commit](#reopening-after-commit). A commit with no
staged writes is a no-op and sends no committed notification.

## Committed notifications

Two post-commit extension points exist, with different owners:

- `IRepositoryCommittedAdvisor<TEntity>` is a type-level notification: it runs once per committing
  repository enlistment that staged at least one write, and receives only the repository. The cache
  package's `AdviceCommittedEvictCache<TEntity>` uses it to publish a new entity-type cache
  generation. A commit with no writes never fires it.
- `IResourceMutationCommittedAdvisor<TEntity>` runs on the resource-mutation path: after a mutation
  stages successfully, `ResourceMutation<TEntity>` prepares and enlists
  the returned callback at the `CommitOrders.Resource` segment. `Prepare(entity, operation)` can
  retain operation data for the callback and performs no external effects. The returned callback
  runs after the transaction commits, in the same ordering as other commit sinks.

The repository registers its completion sink when it enlists and checks whether it staged a write
when that sink runs. Repository-segment sinks precede resource-segment callbacks, including when
several repositories share one unit. The commit does not replay when any sink fails.

## Reopening after commit

A repository reopens only after its own `CommitAsync()` returns successfully. This includes a
standalone commit with no staged writes. The same `IRepository<T>` can serve several
write-and-commit cycles; each new cycle enlists a fresh implicit unit of work:

```csharp
await repository.AddAsync(first);
await repository.CommitAsync();

await repository.AddAsync(second);   // stages into a new unit of work
await repository.CommitAsync();
```

Reads issued between a commit and the next write still resolve against the committed context.

`Begin()` and `Join(uow)` enlist in a caller-owned unit of work and do not reopen the repository.
After commit, confirmed rollback, or uncommitted disposal with confirmed rollback, the
repository's completion sink prevents further reads and writes. Unknown outcomes suppress both
sink kinds; a missing completion guard does not make the old context safe to reuse. Discard the
enlisted repositories after any failed commit, including a post-commit advisor or cleanup
exception.

## Concurrency stamps

EF Core preserves the caller's concurrency stamp while staging an update and uses it as the
original value guarding the write. Immediately before `SaveChangesAsync`, its unit of work rotates
the stamp on each `Modified` `IConcurrency` entry. Every failed save restores the caller-visible
stamp; rollback sinks then run only when the failure has confirmed no-commit evidence. An unknown
save outcome keeps the restored caller stamp without publishing rollback. LinqToDB executes its
guarded update and rotates the stamp during staging, inside the active transaction. A successful
commit followed by a failing commit sink leaves the committed stamp intact in both providers. The
implementations are
`src/Schemata.Entity.EntityFrameworkCore/EfCoreUnitOfWork.cs` and
`src/Schemata.Entity.LinqToDB/LinqToDbRepository.cs`.

## Save preparations

`AddSavePreparation` registers a value projection that synchronizes scalar derived values on
entities already enlisted in the unit of work, at the point where provider-generated write values
(the rotated concurrency stamps) are final. It exists for dependent rows that must record another
entity's final stamp inside the same transaction — the canonical consumer is Flow source binding,
which projects the bound entity's committed stamp onto its binding rows.

Provider timing follows the execution model:

- EF Core queues the preparation and runs it at the commit boundary, after the stamp rotation and
  before `SaveChangesAsync`; the save observes the projected values. A throwing preparation fails
  the commit: stamps restore and the transaction rolls back.
- LinqToDB has already executed the staged write inside the open transaction, so the preparation
  runs synchronously at registration; stage the dependent write that persists the projected value
  afterwards. A throwing preparation surfaces at registration, and disposing the uncommitted unit
  of work rolls the transaction back.

A preparation must only mutate scalar values on entities the caller already holds. It must not
stage or execute writes, resolve services, register further callbacks, or produce external
effects. Registering on a completed or disposed unit of work throws.

## Rollback and disposal

`RollbackAsync` rolls back the transaction and then runs each repository's rollback sink, which
resets its staged write state. Disposing an open unit of work rolls back the same way. Both are safe
to call after the unit of work has already completed. Disposal after committed or unknown completion
runs no rollback sinks. A repository enlisted in an externally supplied unit of work does not
dispose that unit of work — the caller owns its lifetime.

The [request identification reference](../resource/aip-interactions.md#create-update-and-delete)
covers when that evidence releases or finalizes an idempotency reservation.

## Registration

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseEntityFrameworkCore<AppDbContext>((sp, opts) => opts.UseSqlite(connectionString))
        .WithUnitOfWork<AppDbContext>();
```

`AddRepository<TEntity, TImplementation>()` is the only registration overload: call it once per
entity type. It also registers the default `IResourceMutation<>` owner with `TryAddScoped`, so a
closed domain registration wins over the default. `.WithUnitOfWork<TContext>()` registers
`IUnitOfWork<TContext>` as scoped with `TryAddScoped`, so a prior registration wins. Both providers
expose the same method.

## See also

- [overview.md](overview.md) — repository API and per-operation options
- [mutation-pipeline.md](mutation-pipeline.md) — mutation advisors, write results, and the resource
  mutation owner
- [providers.md](providers.md) — EF Core and LinqToDB unit-of-work implementations
