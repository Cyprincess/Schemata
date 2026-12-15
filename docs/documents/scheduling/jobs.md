# Scheduling jobs

Every scheduled unit is an `IScheduledJob`. The scheduler persists a `SchemataJobExecution` row before a fire runs, then `JobExecutionDispatcher` claims due rows and executes the body through the advisor and observer pipeline. Cron, periodic, one-time, `:run`, Resource purge, and scheduled push sends all use that same execution row model.

## Where the code lives

| Package                          | Key files                                                                                                                                                                                                                                                                                                             |
| -------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Skeleton`   | `IScheduledJob.cs`, `JobContext.cs`, `JobRegistration.cs`, `IScheduledJobRegistry.cs`, `IScheduledJobKeyResolver.cs`, `Attributes/ScheduledJobAttribute.cs`, `IJobLifecycleObserver.cs`, `Advisors/IJobExecutionAdvisor.cs`, `Entities/SchemataJobExecution.cs`, `Entities/ExecutionState.cs` |
| `Schemata.Scheduling.Foundation` | `JobExecutionDispatcher.cs`, `JobExecutionLease.cs`, `Settlement/JobSettlement.cs`, `Runtime/DefaultScheduler.Trigger.cs`, `Runtime/DefaultScheduledJobRegistry.cs`, `Runtime/SchemataJobWriteGate.cs`, `RunJobHandler.cs`, `SchedulingResourceRegistration.cs` |
| `Schemata.Resource.Foundation`   | `PurgeJob.cs`, `PurgeJobKeyResolver.cs`, `PurgeHandler.cs`, `PurgeOperationArgs.cs`                                                                                                                                                                                                                                   |

## IScheduledJob

```csharp
public interface IScheduledJob
{
    Task ExecuteAsync(JobContext context, CancellationToken ct);
}
```

The dispatcher creates a scope per selected execution row and rebuilds `JobContext` from durable
data. It resolves the execution's `JobKey` through the registry. Lease and recovery writes use
execution scopes separate from the body. The job can set `context.Execution.Output` to expose
output in Scheduling's operation response.

```csharp
public sealed class ReportJob : IScheduledJob
{
    private readonly IReportService _reports;

    public ReportJob(IReportService reports) { _reports = reports; }

    public async Task ExecuteAsync(JobContext context, CancellationToken ct) {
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

`ArgsJson` is for typed, restart-durable work. Resource purge stores the request filter, language, and force flag there, then `PurgeJob<TEntity>` deserializes the payload when the dispatcher runs the job. `Variables` remains the dictionary channel for caller-supplied values on ordinary job runs.

Read operation identity from the execution returned by `TriggerAsync` after repository add advisors
have run. `OperationMapper.FromExecution` copies its `Name` and `CanonicalName`; it never substitutes
the UID. Applications supply names for `SchemataJob` and `SchemataJobExecution` through repository
add advisors before canonical-name derivation. See [Persistence](persistence.md#resource-naming).

## Stable job keys

A persisted execution stores `JobKey`, not an in-process delegate. The registry resolves that key to the concrete job type when `JobExecutionDispatcher` drains the row.

`SchemataJob.Key` identifies one producer-owned schedule slot; `JobKey` identifies the executable
job type. Resource `Name` is a third, consumer-owned identity. Multiple schedule slots can dispatch
the same job type without sharing a resource name. The schedule handler matches a supplied `Key`
first and preserves the existing row's name when updating that slot.

At startup, `SchedulingInitializer` registers the configured types through `RegisterAll`, which
calls `ResolveKey`. A configured schedule uses `registration:{jobKey}` as its slot. `ResolveKey`
uses the following order both at startup and when resolving a previously unseen type:

1. An existing registry entry for that type.
2. The first non-null answer from the registered `IScheduledJobKeyResolver` implementations.
3. The declared `[ScheduledJob]` key, or a derived key using the type's full name without generic
   arity and dotted short names for generic arguments.

A successful lookup registers the pair in both directions. An explicit `Register<T>()` using no
key takes the declared or derived key directly. Registration rejects conflicting type/key pairs.
The derivation avoids assembly-qualified generic arguments; it does not truncate or enforce a
maximum length.

`Resolve(key)` walks the same registry in reverse: a registered key returns its type, and a miss falls through to the resolvers. A key that satisfies neither fails the execution row.

A key change re-identifies every future row. Rows persisted under a previous key resolve to nothing and their executions fail; the framework carries no translation for them.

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

`OnScheduledAsync` and `OnUnscheduledAsync` run when a schedule is recorded, advanced, paused, or removed. `OnTriggeredAsync` runs after the execution advisors return `Continue` and before the body runs; it returns a plain `Task` and carries no gating result. `OnBlockedAsync` and `OnSkippedAsync` run when an execution advisor blocks or handles the fire; both ship default no-op bodies. Finalization selects the terminal callback from `ExecutionState` after both the schedule and execution settle. A pre-body setup failure persists `Failed` and `RecentError` without an outcome callback; a terminal body failure supplies its exception to both `RecentError` and `OnFailedAsync`. A schedule-stage failure leaves a Running settlement envelope and defers the outcome observer until recovery completes both writes. Terminal observer callbacks are caught, logged at `Warning`, and do not stop the remaining callbacks. `OnTriggeredAsync` runs before the job body's exception boundary, so an observer implementation must return successfully.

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
call ExecuteAsync(context, linkedToken)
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
`IOperationService.CancelAsync` on a `Running` execution cancels that registered source without
removing it — the job body observes `OperationCanceledException` on its linked token — then marks
the row `Cancelled`. Cancellation runs the token's callbacks synchronously on the calling thread;
`CancellationTokenSource` aggregates their failures into an `AggregateException` that surfaces at the
caller. A body cancelled by host shutdown is left `Running` so a later pass reclaims and reruns it.

## Extension points

- Implement `IScheduledJob` to define work.
- Apply `[ScheduledJob]` to pin a stable key.
- Implement `IScheduledJobKeyResolver` for closed-generic or runtime-keyed jobs.
- Implement `IJobLifecycleObserver` (`TryAddEnumerable`) to observe transitions or bridge to other systems.
- Implement `IJobExecutionAdvisor` (`TryAddEnumerable`) to gate a fire before the body runs.

## Caveats

- Advisor `Handle` finalizes the execution as `Skipped`; advisor `Block` finalizes it as `Blocked`.
  Both prevent the job body from running.
- Terminal and schedule-transition observer callbacks are caught, logged at `Warning`, and
  swallowed; a throwing observer does not stop other observers or fail the job. `OnTriggeredAsync`
  runs before that boundary and must return successfully.
- An exhausted body attempt settles `Failed`. If the execution still owns schedule progress,
  a recurring job can advance and a one-time job becomes `Failed`.
- `JobExecutionDispatcher` resolves the job type from `JobKey`; a missing registration fails the execution row instead of loading a CLR type from persisted data.

## See also

- [Overview](overview.md)
- [Triggers](triggers.md)
- [Persistence](persistence.md)
- [Event Integration](event-integration.md)
