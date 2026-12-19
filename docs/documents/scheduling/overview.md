# Scheduling

The scheduling subsystem runs `IScheduledJob` implementations on cron, periodic, or one-time schedules and records every fire as a durable execution row. Jobs are registered through `SchedulingBuilder`, keyed by `IScheduledJobRegistry`, materialized by `DefaultScheduler`, and executed by `JobExecutionDispatcher`. Schedule definitions persist as `SchemataJob` rows; each occurrence persists as a `SchemataJobExecution` row before any job body runs.

## Where the code lives

| Package                                                 | Key files                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| ------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Skeleton`                          | `IScheduler.cs`, `IScheduledJob.cs`, `IScheduledJobRegistry.cs`, `IScheduledJobKeyResolver.cs`, `IScheduleDefinition.cs`, `CronSchedule.cs`, `PeriodicSchedule.cs`, `OneTimeSchedule.cs`, `ScheduleDefinitionMapper.cs`, `JobContext.cs`, `JobRegistration.cs`, `MissedFirePolicy.cs`, `SchemataSchedulingOptions.cs`, `IJobExecutionStore.cs`, `IJobLifecycleObserver.cs`, `Advisors/IJobExecutionAdvisor.cs`, `Attributes/ScheduledJobAttribute.cs`, `Extensions/ScheduledJobServiceCollectionExtensions.cs`, `Entities/SchemataJob.cs`, `Entities/SchemataJobExecution.cs`, `Entities/ScheduleType.cs`, `Entities/JobState.cs`, `Entities/ExecutionState.cs` |
| `Schemata.Scheduling.Foundation`                        | `Features/SchemataSchedulingFeature.cs`, `Builders/SchedulingBuilder.cs`, `Extensions/SchemataBuilderExtensions.cs`, `SchedulingInitializer.cs`, `JobExecutionDispatcher.cs`, `JobExecutionLease.cs`, `JobExecutionScopes.cs`, `DefaultOperationService.cs`, `Settlement/IJobSettlement.cs`, `Settlement/JobSettlement.cs`, `Settlement/MissedFireWindow.cs`, `SchedulingResourceRegistration.cs`, `RunJobHandler.cs`, `CancelOperationHandler.cs`, `WaitOperationHandler.cs`, `Runtime/SchemataJobWriteGate.cs`, `Runtime/DefaultScheduler.cs`, `Runtime/DefaultScheduler.Schedule.cs`, `Runtime/DefaultScheduler.Trigger.cs`, `Runtime/DefaultScheduledJobRegistry.cs`, `Repository/RepositoryJobExecutionStore.cs`, `Repository/Extensions/SchemataSchedulingRepositoryServiceCollectionExtensions.cs` |
| `Schemata.Scheduling.Event`                             | `Features/SchemataSchedulingEventFeature.cs`, `Runtime/EventPublishingJobLifecycleObserver.cs`, `Events/*.cs`, `Attributes/PublishEventAttribute.cs`, `SchemataSchedulingEventOptions.cs`, `Extensions/SchedulingEventBuilderExtensions.cs`, `Extensions/SchedulingBuilderEventExtensions.cs`                                                                                                                                                                                                                                                                                                                                                                 |
| `Schemata.Scheduling.Http` / `Schemata.Scheduling.Grpc` | `Features/SchemataSchedulingHttpFeature.cs`, `Features/SchemataSchedulingGrpcFeature.cs`, `Extensions/SchemataBuilderExtensions.cs`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |

## Startup

`UseScheduling()` on `SchemataBuilder` installs the default closed Scheduling feature and returns
a `SchedulingBuilder<SchemataJob, SchemataJobExecution>`. Install an `IJobExecutionStore` backend
before the host starts. See the [Scheduling guide](../../guides/scheduling.md) for the
repository-backed registration and a runnable job.

The store rides on the application's `IRepository<SchemataJobExecution>` registration, so the persistence engine stays the one the application chose. `SchedulingInitializer` validates the store at startup and the host fails fast when no `IJobExecutionStore` is registered. An application replaces the backend by registering its own `IJobExecutionStore` implementation; job registrations and handlers are unaffected.

`SchemataSchedulingFeature.ConfigureServices` registers:

1. `DefaultScheduledJobRegistry` as `IScheduledJobRegistry` (singleton, `TryAdd`).
2. `JobExecutionDispatcher` as a singleton and hosted service.
3. `DefaultScheduler` as `IScheduler` (singleton, `TryAdd`).
4. `SchemataJobWriteGate` as a singleton, and the four scheduling request handlers (`DefaultScheduleJobHandler`, `DefaultUnscheduleJobHandler`, `DefaultTriggerJobHandler`, `DefaultRescheduleJobHandler`) as keyed `IRequestHandler<,>` services with unkeyed aliases.
5. `SchedulingInitializer` as a hosted service.

`SchedulingInitializer` populates the registry, starts the scheduler, fails expired inline ownership,
arms configured schedules using the selected `TimeProvider`, and reloads persisted `Active` jobs.
Scheduled executions recover after their leases expire. Inline callbacks use renewable leases but
cannot be replayed; live leases remain owned and lease-less rows remain unclassified.

## Resource security

`SchedulingBuilder` implements `IResourceBuilder`. Configure scheduler resource authentication and authorization through the shared extensions before activating a transport:

```csharp
schema.UseSecurity();
schema.UseScheduling()
      .WithAuthentication("Bearer")
      .WithAuthorization()
      .MapHttp();
```

Scheduling management methods carry their own verbs in Resource envelopes. `WithAuthorization()`
activates coarse and handler-stage policy for the job and execution resources. It applies to standard
operations and `run`, `cancel`, and `wait`; List can apply entitlement filtering. Authentication
is a separate selection. Automatic schedule firing does not go through remote management policy.

## SchedulingBuilder

`Schemata.Scheduling.Foundation.Builders.SchedulingBuilder` registers jobs:

| Member                                     | Effect                                                                                                                               |
| ------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------ |
| `WithJob<T>()`                             | Registers `T` as a known job key without arming a schedule. Use this for on-demand jobs triggered through `IScheduler.TriggerAsync`. |
| `WithJob<T>(IScheduleDefinition schedule)` | Registers `T` against an explicit schedule.                                                                                          |
| `WithJob<T>(string cronExpression)`        | Wraps the expression in a `CronSchedule`.                                                                                            |
| `WithJob<T>(TimeSpan delay)`               | One-time fire at `UtcNow + delay` via `OneTimeSchedule`.                                                                             |
| `WithJob<T>(DateTime runTime)`             | One-time fire at the UTC `runTime`.                                                                                                  |
| `AddFeature<T>()`                          | Adds a feature to the Schemata configuration.                                                                                        |

Scheduled overloads register `T` as transient and append a `JobRegistration` with a schedule to `SchemataSchedulingOptions.Jobs`. The scheduleless `WithJob<T>()` appends a known-only registration so on-demand executions can resolve their key after a restart.

## IScheduledJob

```csharp
public interface IScheduledJob
{
    Task ExecuteAsync(JobContext context, CancellationToken ct);
}
```

`JobContext.Job` is the job's canonical name, `JobContext.Variables` carries the deserialized dictionary from `SchemataJob.Variables`, `JobContext.ArgsJson` carries typed persisted arguments, and `JobContext.Execution` points to the `SchemataJobExecution` row the dispatcher is running.

### Subject and navigation

`SchemataJob.Subject`, `SchemataJobExecution.Subject`, and `JobContext.Subject` carry an explicit nullable canonical resource name. Scheduling copies the job's Subject into each durable occurrence. A one-shot trigger uses `JobContext.Subject ?? storedJob.Subject`; the dispatcher restores the persisted value, and `OperationMapper.FromExecution` exposes it as `Operation.Metadata.Subject`.

The producing component owns the association. Report schedules supply the report canonical name, Flow timer jobs supply the process canonical name, and scheduled Push sends copy the caller's `PushContext.Subject`. A one-shot job without an explicit or stored Subject keeps null. The scheduler does not infer `Subject` from job arguments, variables, output, or message context.

Scheduling.Foundation registers `SchedulingLinkContributor<TJob,TExecution>` for the selected persisted entity types. Jobs link to executions using `filter=job="<canonical-job>"`; operations link back to their originating job. Both expose a `subject` relation when Subject matches a registered addressable resource. Transport projectors omit unavailable operations. Core owns standard self, canonical, hierarchy, and pagination relations. Implementation: `Handlers/DefaultScheduleJobHandler.cs`, `Handlers/DefaultTriggerJobHandler.cs`, `Handlers/SchedulingHandlerSupport.cs`, and `Linking/SchedulingLinkContributor.cs` in `src/Schemata.Scheduling.Foundation/`.

The dispatch key identifies the executable type, not the schedule slot or resource name.
See [stable job keys](jobs.md#stable-job-keys) for startup and runtime resolution.

## IScheduler

`IScheduler<TJob, TExecution>` adds materialization and rescheduling for the chosen persisted
types. The base `IScheduler` supplies lifecycle, unscheduling and direct triggering. Scheduling
variables are an `IReadOnlyDictionary<string, string?>`.

`DefaultScheduler` holds the in-memory timers. Scheduling writes a `Pending` occurrence before
arming its timer. `TriggerAsync` persists a one-shot `Pending` execution before returning, so it
is addressable by the execution's resource canonical name before the body runs. A future
`JobContext.StartTime` creates a future-dated occurrence.

## Internal command dispatch

`DefaultScheduler`'s `IScheduler` methods are thin request constructors, not the orchestration
itself. Each opens its own DI scope, resolves `IRequestDispatcher`, and dispatches a request
record — `ScheduleAsync` sends `ScheduleJobRequest` (`ICommand`), `UnscheduleAsync` sends
`UnscheduleJobRequest` (`ICommand`), `TriggerAsync<TJob>` sends `TriggerJobRequest`
(`ICommand<SchemataJobExecution>`), and `RescheduleAsync` sends `RescheduleJobRequest`
(`ICommand`). The matching `Default*JobHandler` classes, registered as
`IRequestHandler<TRequest, TResponse>` (keyed `SchedulingConstants.Handlers.Default`, with an
unkeyed alias), hold the actual materialization logic described above.

Execution finalization is not a request command. `JobExecutionDispatcher` passes the claimed lease
and terminal result to `IJobSettlement<TJob, TExecution>`. See [settlement and recovery](persistence.md#advancing-nextruntime)
for the write order, ownership checks and observer timing.

Registered `IRequestPipelineAdvisor<TRequest,TResponse>` wraps run for each scheduling command, whether it originates from `IScheduler` or a raw dispatcher call. The command closure selects the wrap registration and handler. See [Messaging](../messaging/overview.md) for dispatcher and advice-context behavior.

## Execution model

The `SchemataJobExecution` row is the single durable unit of work for cron, periodic, one-time, and `TriggerAsync` fires. There is one execution path:

- The scheduler is a materializer and timer. `ScheduleAsync` and `TriggerAsync` persist a `Pending` execution row up front, carrying the occurrence's due time in `SchemataJobExecution.StartTime`. An in-memory timer signals the dispatcher when the row comes due; the scheduler does not run job bodies.
- A future-dated occurrence is a `Pending` row whose `StartTime` is in the future. There is no separate `Scheduled` state. `TriggerAsync` with a future `JobContext.StartTime` returns an immediately addressable operation and arms a timer for the due time; the durable row is the restart backstop.
- `JobExecutionDispatcher` claims due rows and expired scheduled leases through the store's
  concurrency-token boundary. The shared execution lease starts after claim, covers setup and body,
  and cancels work if renewal fails, is rejected, or cannot be confirmed before expiry. Pass reads,
  restored execution scopes, and renewal writes use async scopes; heartbeat repositories are separate
  from body repositories. Terminal CAS and requeue writes serialize with that claimant's renewal.
  The settlement owner advances recurring jobs after settlement.
- A Running row with a settlement envelope follows settlement-only recovery after lease expiry.
  Reclaim preserves `Attempt`, skips advisors, trigger notification, and the body, and reuses the
  envelope's exact job projection and next-run value. The `ScheduleVersion` guard remains in force.

Two background services run alongside the scheduler:

- `SchedulingInitializer` starts the scheduler, fails expired inline ownership, arms configured jobs,
  and reloads persisted `Active` schedules.
- `JobExecutionDispatcher` runs as a hosted service draining due `Pending` rows.

The [missed-fire policy](triggers.md#missed-fire-policy) selects the next durable occurrence when
a replayable schedule is overdue.

Schedule writers replace timers after commit; unschedule preserves terminal job outcomes. Explicit
scheduling reactivates a named slot. Registry key/type conflicts throw while identical registrations
remain idempotent. Implementation: `JobExecutionDispatcher.cs`, `JobExecutionLease.cs`,
`Settlement/JobSettlement.cs`, `Handlers/DefaultScheduleJobHandler.cs`,
`Handlers/DefaultUnscheduleJobHandler.cs`, and `Runtime/DefaultScheduledJobRegistry.cs` in
`src/Schemata.Scheduling.Foundation/`.

## Resource bridge

`MapHttp()` and `MapGrpc()` on `SchedulingBuilder` (`Schemata.Scheduling.Http` / `Schemata.Scheduling.Grpc`) expose the scheduling entities as resources. `SchemataJob` gains a `:run` custom method; `SchemataJobExecution` projects to the AIP-151 `Operation` envelope and exposes Schemata read, list, delete, `:cancel`, and `:wait` methods. AIP-151 defines the operation's `name`, `metadata`, `done`, and `error` / `response` result shape; `CancelOperation` and `WaitOperation` belong to the `google.longrunning.Operations` service. Schemata supplies its own HTTP routes for both methods, while the upstream `WaitOperation` RPC has no HTTP binding. Any module can produce operations on this surface by defining an `IScheduledJob` and triggering it through `IScheduler`.

The Resource `:purge` method dispatches `PurgeJob<TEntity>` through the scheduler. `PurgeHandler<TEntity>` serializes `PurgeOperationArgs` into `JobContext.ArgsJson`, and `PurgeJobKeyResolver` maps the stable `purge:{collection}` key back to the closed-generic job type after a restart. Push scheduled sends use the same operation surface; see the [Push overview](../push/overview.md).

## Feature priority table

| Feature                          | Activation               | Priority    |
| -------------------------------- | ------------------------ | ----------- |
| `SchemataSchedulingFeature`      | `schema.UseScheduling()` | 460,000,000 |
| `SchemataSchedulingEventFeature` | `.UseEvent()`            | 460,100,000 |
| `SchemataSchedulingHttpFeature`  | `.MapHttp()`             | 460,200,000 |
| `SchemataSchedulingGrpcFeature`  | `.MapGrpc()`             | 460,300,000 |

## Extension points

- Implement `IScheduledJob` to define job logic.
- Implement `IScheduledJobKeyResolver` to key closed-generic jobs; the `PurgeJob<TEntity>` family resolves through `PurgeJobKeyResolver`.
- Implement `IJobLifecycleObserver` (`TryAddEnumerable`) to observe or bridge lifecycle transitions. Observers are notification-only; gating belongs to `IJobExecutionAdvisor`.
- Implement `IJobExecutionAdvisor` (`TryAddEnumerable`) to gate a fire before the job body runs.
- Implement `IScheduler` to replace the in-memory scheduler with a distributed backend.
- Implement `IJobExecutionStore` to replace the execution-store backend that carries lease, retry-ceiling, and crash-recovery semantics. The default repository-backed provider shipping in `Schemata.Scheduling.Foundation` is installed with `AddSchemataSchedulingRepositoryStore()`.
- Add the Scheduling.Event feature with `UseScheduling().UseEvent()` to publish lifecycle events to the bus.

## Caveats

- `DefaultScheduler` uses in-memory timers. If the host restarts between a job's `NextRunTime` and its fire, `SchemataSchedulingOptions.MissedFirePolicy` decides what happens. See [Triggers](triggers.md).
- The scheduler and its observers require `IRepository<SchemataJob>` and `IRepository<SchemataJobExecution>` in the container — a missing registration throws. Configure a persistence provider (EF Core or LinqToDB) before activating scheduling, and install an `IJobExecutionStore` backend (`AddSchemataSchedulingRepositoryStore()` or a custom implementation); startup fails without one.
- `JobExecutionDispatcher` can run on multiple workers against the same store, but `DefaultScheduler` itself remains single-node timer ownership.

## See also

- [Triggers](triggers.md)
- [Jobs](jobs.md)
- [Persistence](persistence.md)
- [Event Integration](event-integration.md)
- [HTTP Transport](http.md)
- [gRPC Transport](grpc.md)
