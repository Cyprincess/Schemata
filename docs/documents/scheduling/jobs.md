# Scheduling jobs

Every scheduled unit is an `IScheduledJob`. The scheduler persists a `SchemataJobExecution` row before a fire runs, then `JobExecutionDispatcher` claims due rows and executes the body through the advisor and observer pipeline. Cron, periodic, one-time, `:run`, Resource purge, and scheduled push sends all use that same execution row model.

## Where the code lives

| Package                          | Key files                                                                                                                                                                                                                                                                                                             |
| -------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Skeleton`   | `IScheduledJob.cs`, `JobContext.cs`, `JobRegistration.cs`, `IScheduledJobRegistry.cs`, `IScheduledJobKeyResolver.cs`, `Attributes/ScheduledJobAttribute.cs`, `IJobLifecycleObserver.cs`, `Advisors/IJobExecutionAdvisor.cs`, `Entities/SchemataJobExecution.cs`, `Entities/ExecutionState.cs` |
| `Schemata.Scheduling.Foundation` | `JobExecutionDispatcher.cs`, `JobExecutionLease.cs`, `Settlement/JobSettlement.cs`, `Runtime/DefaultScheduler.Trigger.cs`, `Runtime/DefaultScheduledJobRegistry.cs`, `RunJobHandler.cs`, `SchedulingResourceRegistration.cs` |
| `Schemata.Resource.Foundation`   | `PurgeJob.cs`, `PurgeJobKeyResolver.cs`, `PurgeHandler.cs`, `PurgeOperationArgs.cs`                                                                                                                                                                                                                                   |

## IScheduledJob

```csharp
public interface IScheduledJob
{
    Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct);
}
```

The dispatcher binds the persisted propagation snapshot to the execution boundary that listed the row.
The registered scope factory selects the body scope. The dispatcher restores that scope before
resolving the job, execution advisors and lifecycle observers, and passes the same `AdviceContext`
to the advisors and the job. Claim, lease verification, renewal and settlement use the same bound
snapshot in separate scopes. Recovery of a staged settlement restores the snapshot and completes
settlement without rerunning the body. Jobs that invoke domain requests use `IRequestExecutor`
with `parent` rather than calling the public dispatcher again. The job can set
`context.Execution.Output` to expose output in Scheduling's operation response.

```csharp
public sealed class ReportJob : IScheduledJob
{
    private readonly IReportService _reports;

    public ReportJob(IReportService reports) { _reports = reports; }

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        var result = await _reports.GenerateDailyReportAsync(ct);
        if (context.Execution is not null) {
            context.Execution.Output = JsonSerializer.Serialize(result);
        }
    }
}
```

Register a scheduled job through `SchedulingBuilder.WithJob<T>`:

```csharp
schema.UseScheduling()
      .WithJob<ReportJob>("0 8 * * *");  // daily at 08:00 UTC
```

`UseScheduling()` activates the dispatcher, which runs executions through the `IJobExecutionStore` contract (lease, retry ceiling, crash recovery). Install the default repository-backed store with `builder.Services.AddSchemataSchedulingRepositoryStore()` from `Schemata.Scheduling.Foundation`, or register a custom `IJobExecutionStore` to run against a different backend; startup fails when no store is registered.

Register an on-demand job without a schedule through `WithJob<T>()`. That records the type in `SchemataSchedulingOptions.Jobs` so the registry can resolve executions after a restart without arming a timer at startup.

### Internal registration helper

`AddScheduledJob<T>()` on `IServiceCollection` makes the same known-only registration and exists for **feature authors**: it lets a package register a job while depending on `Schemata.Scheduling.Skeleton` alone, instead of pulling in `Schemata.Scheduling.Foundation`. Application code registers jobs through `WithJob<T>()`.

## JobContext

`JobContext` is the per-fire payload passed to `IScheduledJob.ExecuteAsync`:

| Property         | Source and purpose                                                                                                                          |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------- |
| `Job`            | Caller-supplied or stored canonical job name; `null` for a one-shot fire with no associated job resource. |
| `Variables`      | Free-form caller variables serialized through `SchemataJob.Variables`.                                                                      |
| `ExecutionUid`   | Optional caller-reserved execution UID. It is storage identity, not a prediction of the operation name. |
| `StartTime`      | Scheduler-managed due time. Future values create future-dated `Pending` rows.                                                               |
| `Method`         | Custom method verb that produced the long-running operation, for example `purge`; ordinary scheduled fires leave it `null`.                 |
| `JobKey`         | Stable key used by `IScheduledJobRegistry` to resolve the job type.                                                                         |
| `ArgsJson`       | Serialized typed arguments replayed by the job body. `PurgeJob<TEntity>` deserializes this into `PurgeOperationArgs`.                       |
| `Execution`      | The `SchemataJobExecution` row currently being run. Jobs set `Execution.Output` before returning to persist an operation response.          |
| `OccurrenceJob`  | The originating job instance passed to execution observers for a scheduled occurrence. This reference is available in-process and can differ from the current row in storage. |

`ArgsJson` is for typed, restart-durable work. Resource purge stores the request filter, language, and force flag there, then `PurgeJob<TEntity>` deserializes the payload when the dispatcher runs the job. `Variables` remains the dictionary channel for caller-supplied values on ordinary job runs.

`RunJobHandler<TJob, TExecution>` validates the stored job's canonical identity, registered key,
and runnable job service. It merges variables with Ordinal keys, with request values overriding
stored values for that fire only, then calls the selected `IScheduler<TJob, TExecution>` with the
current `AdviceContext`. The default scheduler submits the trigger through the current executor,
and `OperationMapper` projects the returned execution row.

Read operation identity from the execution returned by `TriggerAsync` after repository add advisors
have run. `DefaultScheduler` populates `Job`, `JobKey`, `ExecutionUid`, `StartTime`, and
`Execution` on `JobContext` only after receiving the server execution row; failure, cancellation,
or a missing reply leaves `JobContext` unchanged. `OperationMapper.FromExecution` copies its
`Name` and `CanonicalName`; it never substitutes the UID. Applications supply names for
`SchemataJob` and `SchemataJobExecution` through repository add advisors before canonical-name
derivation. See [Persistence](persistence.md#resource-naming).

## Stable job keys

A persisted execution stores `JobKey`, not an in-process delegate. The registry resolves that key to the concrete job type when `JobExecutionDispatcher` drains the row.

`SchemataJob.Key` identifies one producer-owned schedule slot; `JobKey` identifies the executable
job type. Resource `Name` is a third, consumer-owned identity. Multiple schedule slots can dispatch
the same job type without sharing a resource name. The schedule handler matches a supplied `Key`
first and preserves the existing row's name when updating that slot.

Calls that reconcile an observed schedule through the current `AdviceContext` can supply a
`ScheduleRevision` to `ScheduleAsync` or `UnscheduleAsync`. Scheduling compares the job UID and
schedule version before writing. A mismatch raises `ScheduleRevisionConflictException` and leaves
the current job and its occurrences unchanged. A matching `ScheduleAsync` revision replaces the
schedule generation even for equivalent inputs. The zero revision expects an empty slot.
Without a revision, equivalent inputs and execution context retain the existing generation.

At startup (and when `DefaultScheduledJobRegistry` is constructed with `IOptions<SchemataSchedulingOptions>`),
configured job types are registered through `RegisterAll`, which computes the key from the first
matching `IScheduledJobKeyResolver`, else the declared `[ScheduledJob]` key, else a derived key
using the type's full name without generic arity and dotted short names for generic arguments.
A configured schedule uses `registration:{jobKey}` as its slot.

`TriggerAsync<TJob>()` uses the caller's `ResolveKey(type)` result to address the job. The executor
decides whether the key is eligible: `Resolve(key)` matches registered names case-sensitively and
allows resolvers to supply concrete, closed `IScheduledJob` types. This applies both locally and
through RabbitMQ. A schedule may omit its job key; a trigger requires it. A trigger for a persisted
plan must also match that plan's key. Key derivation avoids assembly-qualified generic arguments
and does not truncate the result.

An explicit `Register<TJob>(key)` changes the key for that closed type and releases its old key.
A key already owned by a different type is rejected without changing either mapping. Default
registration and resolver lookups preserve accepted mappings and do not create aliases for them.

Future submissions use the new key. A producer that reconciles an existing slot can replace its
pending occurrence without changing the slot's resource name. Other persisted executions retain
their original keys: an unbound key fails to dispatch, and a reused key addresses its new owner.
Reconcile or retire outstanding work before reusing a key for a different type.

Use `[ScheduledJob("reports.daily")]` to pin the declared key across a type rename. The
[cron recipe](../../cookbook/cron-jobs.md#step-1-implement-the-job) shows the declaration.
Use `IScheduledJobKeyResolver` when a job needs a custom mapping. Resource purge uses
`PurgeJobKeyResolver` to map `PurgeJob<TEntity>` to `purge:{collection}` and resolve the key back
through the registered resource type.

## IJobExecutionAdvisor

```csharp
public interface IJobExecutionAdvisor : IAdvisor<JobContext>;
```

The advisor pipeline runs before the job body and is the only gate on a fire:

- `Continue` proceeds to observer notification and then the job body.
- `Handle` finalizes the execution as `Skipped` and fires `OnSkippedAsync`.
- `Block` finalizes the execution as `Blocked` and fires `OnBlockedAsync`.

Register advisors via `TryAddEnumerable`:

```csharp
services.TryAddEnumerable(
    ServiceDescriptor.Scoped<IJobExecutionAdvisor, MyJobExecutionAdvisor>());
```

## IJobLifecycleObserver

`IJobLifecycleObserver` is the application notification and bridge extension point. It is
notification-only: no observer result gates the fire.

```csharp
public interface IJobLifecycleObserver
{
    Task OnScheduledAsync(SchemataJob job, CancellationToken ct = default);
    Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct = default);

    Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct = default);

    Task OnBlockedAsync(SchemataJob job, JobContext context, CancellationToken ct = default)
        => Task.CompletedTask;

    Task OnSkippedAsync(SchemataJob job, JobContext context, CancellationToken ct = default)
        => Task.CompletedTask;

    Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct = default);
    Task OnFailedAsync(
        SchemataJob job, JobContext context, Exception exception, CancellationToken ct = default);
}
```

`OnScheduledAsync` reports committed scheduling, startup re-arms, and each recurring settlement
that arms the next occurrence, including recovered settlement. A recurring cancellation reports
`OnScheduledAsync` only when it owns and rearms a successor. `OnUnscheduledAsync` reports an explicit
committed pause, not retirement of a terminal timer. `OnTriggeredAsync` runs after execution advisors
permit the fire and before the body, with the same `JobContext` instance the job receives. Use an
execution advisor for admission; the observer has no admission result. A pre-body setup or
notification failure can settle
the fire as Failed without entering the body. `OnSucceededAsync`, `OnFailedAsync`, `OnBlockedAsync`,
and `OnSkippedAsync` run only after both execution and schedule settlement succeed. A staged
settlement awaiting recovery defers the outcome notification. A body error that will be retried
does not emit a terminal notification.

### Advisor outcomes

| Advisor result | Execution row state                                                | Observer fired    | Schedule                            |
| -------------- | ------------------------------------------------------------------ | ----------------- | ----------------------------------- |
| `Continue`     | `Succeeded` after `ExecuteAsync` returns, or `Failed` if it throws | `OnTriggeredAsync`, then `OnSucceededAsync` / `OnFailedAsync` | Advances (recurring jobs) |
| `Handle`       | `Skipped`                                                          | `OnSkippedAsync`  | Advances to the next occurrence     |
| `Block`        | `Blocked`                                                          | `OnBlockedAsync`  | Advances to the next occurrence     |

`Handle` fits work that an external system already handled. `Block` fits a prerequisite that is not
met; the recurring schedule still materializes its next occurrence, so the job retries on the next
computed fire time.

## Execution flow

```text
SchemataJobExecution row is Pending and due
  |
  v
JobExecutionDispatcher claims Pending -> Running
  |
  v
IJobExecutionAdvisor pipeline
  |-- Continue: proceed
  |-- Handle: finalize Skipped, fire OnSkippedAsync
  |-- Block:  finalize Blocked, fire OnBlockedAsync
  |
  v
IJobLifecycleObserver.OnTriggeredAsync notifications (no gating)
  |
  v
resolve IScheduledJob from JobKey
call ExecuteAsync(context, adviceCtx, linkedToken)
  |-- returns: settle Succeeded and persist Output
  |-- throws: requeue with backoff if attempts remain, otherwise settle Failed
  |-- host shutdown cancellation: Running remains eligible for lease recovery
```

`JobExecutionDispatcher` passes terminal results to `IJobSettlement<TJob, TExecution>`.
A recoverable settlement envelope resumes the write, not the body. See [settlement and
recovery](persistence.md#advancing-nextruntime) for durable ordering and schedule guards.

## Cancelling a running execution

The dispatcher and inline operations register every in-flight body with the singleton
`IActiveExecutionRegistry` (`ActiveExecutionRegistry`), keyed by execution UID and holding the
lease's linked source. `JobExecutionLease` registers on start, releases the registration when it
disposes, and the registry disposes the source that the winning removal took ownership of.
`IOperationService.CancelAsync` first commits the guarded `Cancelled` transition. The winning
commit signals only the matching execution UID before timer work or lifecycle notifications.
Scheduling passes the signal as `IJobExecutionStore.TrySettleAsync`'s `onCommitted` callback for
both scheduled occurrences and independent executions. For an occurrence, the store joins the job's
unit of work and registers the callback on that unit. For an independent execution, the selected
store owns any transaction it needs. The callback runs once after a confirmed commit, before
repository committed advisors. Store decorators forward `onCommitted`. A lost write, rollback,
or unknown commit outcome does not invoke the callback.
The registration stays in place until the lease disposes it. Token callbacks run synchronously; callback failures
surface at the caller without undoing the commit or preventing required timer work. Host shutdown
instead leaves a scheduled body `Running` for lease recovery.

## Extension points

- Implement `IScheduledJob` to define work.
- Apply `[ScheduledJob]` to pin a stable key.
- Implement `IScheduledJobKeyResolver` for closed-generic or runtime-keyed jobs.
- Implement `IJobLifecycleObserver` (`TryAddEnumerable`) to observe transitions or bridge to other systems.
- Implement `IJobExecutionAdvisor` (`TryAddEnumerable`) to gate a fire before the body runs.

## Caveats

- Advisor `Handle` finalizes the execution as `Skipped`; advisor `Block` finalizes it as `Blocked`.
  Both prevent the job body from running.
- Ordinary terminal and schedule-transition observer failures are logged at `Warning` and
  isolated from later observers. Committed execution cancellation and unscheduling run timer work
  and their scheduling notifications independently of the request token; a restored scope's
  effective cancellation token still applies. A repository commit advisor can report request
  cancellation to the caller after the write is committed. A failure from `OnTriggeredAsync`
  prevents the body from running.
- An exhausted body attempt settles `Failed`. If the execution still owns schedule progress,
  a recurring job can advance and a one-time job becomes `Failed`.
- `JobExecutionDispatcher` resolves the job type from `JobKey`; a missing registration fails the execution row instead of loading a CLR type from persisted data.

## See also

- [Overview](overview.md)
- [Triggers](triggers.md)
- [Persistence](persistence.md)
- [Event Integration](event-integration.md)
