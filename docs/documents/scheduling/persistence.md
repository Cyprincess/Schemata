# Scheduling persistence

`SchemataJob` stores schedules and `SchemataJobExecution` stores each occurrence. The execution
row also backs Scheduling's operation projection directly.

## Where the code lives

| Package                          | Key files                                                                                                                                                                                                                                                                                          |
| -------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Skeleton`   | `Entities/SchemataJob.cs`, `Entities/SchemataJobExecution.cs`, `Entities/ScheduleType.cs`, `Entities/JobState.cs`, `Entities/ExecutionState.cs`, `ScheduleDefinitionMapper.cs`, `JobContext.cs`, `IScheduleStartupSource.cs`, `IScheduleTransaction.cs`                                                                           |
| `Schemata.Scheduling.Foundation` | `SchedulingInitializer.cs`, `JobExecutionDispatcher.cs`, `JobExecutionLease.cs`, `Settlement/JobSettlement.cs`, `Handlers/SchedulingHandlerSupport.cs`, `Repository/RepositoryJobExecutionStore.cs`, `Runtime/DefaultScheduler.Schedule.cs`, `Runtime/DefaultScheduler.Trigger.cs`, `Runtime/ScheduleTransaction.cs`, `SchedulingResourceRegistration.cs`, `RunJobHandler.cs`, `CancelOperationHandler.cs`, `WaitOperationHandler.cs` |

## SchemataJob

`[Table("SchemataJobs")]`, `[CanonicalName("jobs/{job}")]`, `[PrimaryKey(nameof(Uid))]`, with unique
indexes on `Name` and `Key`. Implements `IIdentifier`, `ICanonicalName`, `IConcurrency`, and
`ITimestamp`.

Index metadata follows the generic `IndexAttribute.Filter` path: EF Core passes a declared filter
to `HasFilter`, and LinqToDB schema provisioning remains application-owned. Consumers own their
production index DDL.

| Column                      | Description                                                              |
| --------------------------- | ------------------------------------------------------------------------ |
| `Uid`                       | Stable entity identifier.                                                |
| `Name`                      | Resource-name segment used by `CanonicalName`.                           |
| `CanonicalName`             | Public job name in the `jobs/{job}` collection.                          |
| `Timestamp`                 | Concurrency token.                                                       |
| `CreateTime` / `UpdateTime` | Audit timestamps.                                                        |
| `Key`                       | Optional producer-owned schedule slot, independent of resource `Name` and dispatch `JobKey`. |
| `JobKey`                    | Stable job key resolved through `IScheduledJobRegistry`.                 |
| `ScheduleVersion`           | Schedule-generation identifier checked during recovery.                  |
| `ScheduleType`              | Discriminator for `OneTime`, `Periodic`, or `Cron`.                      |
| `NextRunTime`               | Next computed fire time; `null` for terminal one-time schedules.         |
| `IntervalTicks`             | Interval ticks for periodic entries.                                     |
| `AnchorTime`                | Periodic schedule anchor.                                                |
| `CronExpression`            | Cron expression for cron entries.                                        |
| `ArgsJson`                  | Serialized typed arguments consumed through `JobContext.ArgsJson`.       |
| `Variables`                 | Serialized free-form `JobContext.Variables`.                             |
| `MessageContext`            | Internal dictionary snapshot captured through enumerable message propagators when scheduling; copied into each execution. |
| `Replay`                    | Whether missed-fire policy may re-fire after a missed window or restart. |
| `State`                     | `JobState` lifecycle value.                                              |
| `RecentRunTime`             | Wall-clock time of the most recent fire.                                 |
| `RecentError`               | Diagnostic message from the most recent failed fire.                     |

### ScheduleType

```csharp
public enum ScheduleType { OneTime, Periodic, Cron }
```

### JobState

```csharp
public enum JobState { Active, Paused, Completed, Failed, Cancelled }
```

`Active` jobs are loaded by `SchedulingInitializer` on startup. `Paused` jobs are recorded but not armed. `Completed`, `Failed`, and `Cancelled` are terminal job states.

## SchemataJobExecution

`[Table("SchemataJobExecutions")]`, `[CanonicalName("operations/{operation}")]`, `[PrimaryKey(nameof(Uid))]`. Implements `IIdentifier`, `ICanonicalName`, `IConcurrency`, `ISoftDelete`, and `ITimestamp`. The public wire form is `Operation`; external callers can read, list, delete, `:cancel`, and `:wait` rows through the scheduling resource bridge.

| Column                      | Description                                                                                              |
| --------------------------- | -------------------------------------------------------------------------------------------------------- |
| `Uid`                       | Stable execution identifier.                                                                             |
| `Name`                      | Resource-name segment used by `CanonicalName`.                                                           |
| `CanonicalName`             | Public operation name in the `operations/{operation}` collection.                                        |
| `Timestamp`                 | Concurrency token used for dispatcher row claims.                                                        |
| `CreateTime` / `UpdateTime` | Audit timestamps.                                                                                        |
| `DeleteTime` / `PurgeTime`  | Soft-delete timestamps for operation retention.                                                          |
| `Job`                       | Resolved canonical job name; short-name triggers copy the matched job's canonical name before persistence. `null` represents an execution without a job resource. |
| `Method`                    | Custom method verb that dispatched the operation; `null` for ordinary scheduled fires.                   |
| `JobKey`                    | Stable key that resolves the job type after restart.                                                     |
| `ArgsJson`                  | Serialized typed arguments replayed by the job body.                                                     |
| `ScheduleVersion`           | Generation copied from the originating schedule. |
| `OccurrenceTime`           | The schedule slot timestamp; explicit runs leave it unset. A retry can move `StartTime` without changing its slot. |
| `Variables`                 | Persisted free-form string variables replayed in the job context. |
| `MessageContext`            | Persisted propagator snapshot for claim, lease, execution and settlement. See [execution scopes](jobs.md#ischeduledjob). |
| `State`                     | `ExecutionState` lifecycle value.                                                                        |
| `StartTime`                 | Due time recorded by the scheduler before the body runs. Future values keep the row `Pending` until due. |
| `EndTime`                   | Wall-clock end time, set when the execution finishes.                                                    |
| `RecentError`               | Diagnostic message captured on failure.                                                                  |
| `Output`                    | Serialized result document exposed under the operation response. |
| `Attempt`                   | Number of body claims, including body recovery claims. Settlement-only reclaim leaves it unchanged. |
| `LeaseExpireTime`           | Ownership expiration renewed during scheduled or inline execution. |
| `SettlementState`           | Terminal execution result awaiting schedule and execution settlement. Its presence marks a recoverable envelope. |
| `SettlementEndTime`         | Persisted execution completion instant used during replay. |
| `SettlementError`           | Persisted terminal execution error. |
| `SettlementJobState`        | Projected job lifecycle state. |
| `SettlementRecentRunTime`   | Projected recent-run instant. |
| `SettlementRecentError`     | Projected recent-run error. |
| `SettlementNextRunTime`     | Exact next occurrence to persist and materialize during replay. |

### ExecutionState

```csharp
public enum ExecutionState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Blocked,
    Skipped,
}
```

State transitions are:

| From                  | To          | Writer                                                                                           |
| --------------------- | ----------- | ------------------------------------------------------------------------------------------------ |
| none                  | `Pending`   | `DefaultScheduler.ScheduleAsync` or `DefaultScheduler.TriggerAsync` materializes the occurrence. |
| `Pending`             | `Running`   | `JobExecutionDispatcher` claims the row using the concurrency token.                             |
| `Running`             | `Succeeded` | Dispatcher after `IScheduledJob.ExecuteAsync` returns.                                           |
| `Running`             | `Failed`    | Dispatcher when the job body throws or the job key cannot resolve.                               |
| `Running`             | `Blocked`   | Dispatcher when an execution advisor returns `Block`.                                            |
| `Running`             | `Skipped`   | Dispatcher when an execution advisor returns `Handle`.                                           |
| `Pending` / `Running` | `Cancelled` | `CancelOperationHandler` for non-terminal operations.                                            |
| `Running`             | `Failed`    | Initializer or dispatch pass when inline execution ownership has expired. |

`Succeeded`, `Failed`, `Cancelled`, `Blocked`, and `Skipped` are terminal. `OperationMapper`
sets `done` for all five. A successful operation carries `response`; terminal failures, blocks
and skips carry `error` with code `UNKNOWN` (2), and cancellation uses `CANCELLED` (1).
The `wait` resource method polls until `done` or its deadline, then reads the current operation
snapshot. It neither cancels nor settles the execution. Cancellation
of an already-terminal operation returns `FAILED_PRECONDITION`; a missing execution returns
`NOT_FOUND`. These methods act on Scheduling operations, not on operations outside its store.

## Resource naming

Applications register `IRepositoryAddAdvisor<SchemataJob>` and
`IRepositoryAddAdvisor<SchemataJobExecution>` implementations through `TryAddEnumerable` to assign
missing names. Their order must precede `AdviceAddCanonicalName.DefaultOrder` (120,000,000).
Explicit caller names remain valid; canonical-name derivation still runs afterward. The scheduler
does not generate resource names or fall back to a UID when naming is absent.

`DefaultScheduleJobHandler` looks up a supplied `Key` before considering a resource name. With no
`Key`, it can match an explicit `Name` or `CanonicalName`. A matched row retains its stored identity;
a new row runs repository add advisors before executions or timers reference it. Configured jobs
use `registration:{JobKey}` slots. Report schedules, Flow timers, and actor reminders also use
schedule-slot keys and resolve the stored canonical name when removing a schedule.

`TriggerAsync` returns the added execution. `JobContext.ExecutionUid` reserves only its UID;
callers must use the returned canonical name for polling. `OperationMapper.FromExecution` copies
the stored `Name` and `CanonicalName` without synthesizing either from a UID.

Implementation: `src/Schemata.Scheduling.Skeleton/Entities/SchemataJob.cs`,
`src/Schemata.Scheduling.Foundation/Handlers/DefaultScheduleJobHandler.cs`,
`src/Schemata.Scheduling.Foundation/Handlers/DefaultTriggerJobHandler.cs`, and
`src/Schemata.Scheduling.Skeleton/OperationMapper.cs`.

### Inline operations

`IOperationService.ExecuteAsync(method, execute, ct)` accepts a
`Func<Operation, CancellationToken, ValueTask<string?>>`. `DefaultOperationService` creates the
`Running` execution through `IResourceMutation<SchemataJobExecution>` before invoking the callback
with its persisted operation identity. The row carries a renewable lease and no `JobKey`.
After creation and cancellation registration, the service confirms the persisted ownership stamp
through the lease owner's `IJobExecutionStore.TryRenewLeaseAsync` before entering the callback.
Cancellation during a creation committed advisor is therefore observed before callback entry.
`JobExecutionLease` renews ownership through `IJobExecutionStore` in fresh message execution scopes,
restoring the persisted execution snapshot before resolving storage. It registers the callback token
with the same `IActiveExecutionRegistry` singleton as scheduled jobs, keyed by execution UID;
disposing the lease releases that registration and the registry disposes the source. Terminal and
retry writes use the same snapshot in their own fresh scopes. Local `CancelAsync` signals that token
after a confirmed cancellation commit, stopping further cooperative heartbeat work. The registry's
cancellation is synchronous: callbacks run on the calling thread, and `CancellationTokenSource`
aggregates their failures into an `AggregateException` that surfaces at the caller. Releasing the
message scopes can contribute its own cleanup failures to that aggregation.
An already in-flight renewal may win the first CAS; cancellation disposes that failed scope, reads
once through a fresh scope, and either preserves a terminal winner or settles the current stamp.
A second unresolved nonterminal race is an explicit error. Remote cancellation is observed by the
next rejected renewal; callback code must cooperate with cancellation.

An ordinary callback exception, including an unrelated `OperationCanceledException`, produces a
`Failed` operation. Cancellation of the actual callback token propagates. Caller cancellation uses
a bounded terminal write while ownership remains confirmed; a competing cancellation wins through
the row's concurrency token. A callback result never overwrites a competing terminal transition.
An expired inline lease becomes `Failed` because a captured callback cannot be replayed. A
lease-less Running row has no reliable owner evidence and is left unchanged, regardless of its age.
The repository execution-store provider throws when a required transition is vetoed as `NoWrite`.
Its `false` result denotes an optimistic concurrency loss. Provider replacements must preserve that
distinction; the generic lease consumes only `IJobExecutionStore`.
The lease stops renewal and relinquishes its transition right before awaiting a terminal/requeue
write. If commit or a committed advisor throws, the original error propagates and cleanup does not
attempt another terminal write. A precommit failure leaves the previous durable lease for recovery;
a postcommit failure preserves the committed outcome while reporting the observer error.

Implementation: `src/Schemata.Scheduling.Skeleton/IOperationService.cs` and
`src/Schemata.Scheduling.Foundation/DefaultOperationService.cs`.


## Startup loading

The host awaits `SchedulingInitializer.StartAsync`. It registers job types, starts the selected
scheduler, reads the persisted Active snapshot, and settles inline Running rows with expired ownership.
It reconciles startup-source declarations first (including the effective Report definitions), then
option registrations, then unmatched Active rows. Declarations match by `Key` when present, or by
canonical name or `Name` when the declaration has no slot key. A matched row is processed once.
Unchanged declarations recover from the stored context and occurrence. Changes and new declarations
use the selected scheduler's execution-side `ScheduleAsync`. The Active snapshot read can retry;
source errors and uncertain write results fail startup without replaying the write.

Recovery re-reads the job inside the schedule write transaction. The current row must remain Active
and match the captured `ScheduleVersion` and `NextRunTime`. A pause, deletion, or newer generation
makes the recovery request obsolete. Native repository stamp checks still apply at write time.
Explicit `ScheduleAsync` can re-arm a paused slot. An Active slot reuses its generation only when
both its effective definition and captured context match. Context comparisons use Ordinal keys and
values, so an omitted entry differs from an explicit null. A changed context rotates the generation
and replaces its pending occurrence in the same transaction.

Known-only registrations, created by `WithJob<T>()` (or by the internal helper a feature uses to do the same), do not create `SchemataJob` rows during startup. They populate the registry so persisted `SchemataJobExecution.JobKey` values can resolve when the dispatcher drains pending rows.

## Materializing executions

A schedule slot is identified by the job's canonical name, schedule version, and occurrence
time. Schedule writes and recurring settlement retain an existing Running owner for the slot,
including an expired lease or staged settlement. If there is no Running owner, they keep one
Pending row for the slot, or create one when the job has a next run time. Recovery does not advance
past a Running owner just to apply missed-fire policy. They cancel superseded
Pending rows without replacing Running owners. Unscheduling an active job pauses it and
cancels its Pending occurrences across all generations. If the job is already inactive, cleanup
targets only its current generation; if the job is absent, cleanup targets the default generation.
Both cancellation paths leave Running occurrences and explicit runs alone.

`DefaultScheduler.TriggerAsync<TJob>` persists and returns a separate one-shot `Pending` row
even when it references a scheduled job. The caller can supply `JobContext.ExecutionUid`,
`Method`, `ArgsJson`, and `StartTime`. A future `StartTime` becomes a future-dated operation;
a missing `StartTime` makes it due immediately. The timer signals the dispatcher; the dispatcher
claims due work through the execution store.

Resource purge uses `TriggerAsync<PurgeJob<TEntity>>`. `PurgeHandler<TEntity>` serializes `PurgeOperationArgs` into `ArgsJson`, `PurgeJobKeyResolver` resolves the stable `purge:{collection}` key, and `PurgeJob<TEntity>` writes its `PurgeResponse` to `JobContext.Execution.Output`.

## Advancing `NextRunTime`

After a successful, skipped, blocked, or terminally failed fire, `JobExecutionDispatcher` hands the claimed lease and the post-fire fields to `IJobSettlement<TJob, TExecution>`. `JobSettlement` computes the job projection and next run once and copies them with the terminal execution result into the execution-row settlement envelope. Shared repositories commit the job projection, replacement `Pending` occurrence, terminal execution, and envelope clearing in one unit of work. Repositories that cannot share a unit first commit the Running envelope, then persist the job and pending occurrence, and only then mark the execution terminal. A schedule-stage failure therefore leaves the Running envelope available for recovery, and lifecycle outcome observers run only after both schedule and execution settlement succeed.

An expired Running row with an envelope is reclaimed through `TryReclaimSettlementAsync`
without incrementing `Attempt`. Recovery enters `IJobSettlement` without rerunning execution
advisors, trigger observers, or the body. It restores the exact projected job values and next
occurrence. The job write requires the same `ScheduleVersion` plus matching progress: after
reclaim, the current progress must match the saved original, or the already-written projection
including its expected error. This prevents an old execution from moving a newer schedule.
Successful terminal settlement clears the envelope.

Settlement of the current recurring occurrence materializes a successor when one exists and arms
its timer after commit. A recurring job can remain `Active` without a next occurrence. A failed
one-time job becomes `Failed`; a successful, skipped, blocked, or cancelled one-time occurrence
makes the job `Completed`. A terminal projection clears `NextRunTime` and retires only the timer
for that occurrence. A delayed callback cannot remove the timer of a newer generation.

Periodic jobs advance by adding `IntervalTicks` to the previous `NextRunTime`. Cron jobs and other mapped schedules round-trip through `ScheduleDefinitionMapper.ToDefinition(job)`, evaluating the next occurrence after the job's current `NextRunTime` when one is set.

`MissedFirePolicy.FireAll` replays every missed occurrence through the dispatcher's advance loop, bounded by `SchemataSchedulingOptions.MaxMissedWalk` (default 100,000) so a long-down host cannot materialize an unbounded backlog.

## Row writers and lock order

Writer sets overlap across the two tables:

- `SchemataJobExecution`: scheduling and trigger handlers materialize `Pending` rows; dispatcher
  claims, renewals, retry requeues, settlement, and inline operations use the execution-store CAS
  contract. The initializer and each dispatch pass fail expired inline ownership. Inline callbacks
  remain distinct from replayable scheduled jobs through the existing `JobKey` field.
- `SchemataJob`: schedule handlers write configuration and schedule state. Explicit unscheduling
  pauses `Active` or `Completed` jobs, rotates the schedule version and cancels associated pending
  occurrences. It preserves historical execution results, independent manual executions, and
  running bodies. `Paused`, `Failed`, and `Cancelled` jobs keep their state and version. Explicit
  scheduling can reactivate a terminal slot. Settlement owns the execution-result fields.

Schedule, trigger, job settlement, unschedule, and inline creation use `IResourceMutation<TEntity>`
for their resource writes. `IJobExecutionStore` owns execution transitions. The repository-backed
store uses `IResourceMutation<TExecution>` for joined writes and for standalone inline or manual
cancellation, so mutation vetoes and committed advisors apply on both paths. Standalone
cancellation uses a separate transaction. Standalone operation lookups read persisted snapshots so
a prior lookup on the same store does not mask the committed cancellation. Joined lookups stay in
the caller's unit of work. A confirmed write updates the supplied execution's concurrency stamp
and clears its lease even if a post-commit callback reports an error.
A replacement store owns its cancellation write; Scheduling does not open a repository
transaction on its behalf. For standalone claims, renewals, requeues, settlement without a commit
callback, and expired ownership recovery, the repository-backed store uses guarded repository writes.

Repository transactions and concurrency tokens govern job and occurrence changes.
`DefaultScheduler.Gate` protects the in-memory timer table; it does not serialize database writes.

Schedule and unschedule commands commit persistent state before replacing or retiring the existing
timer. A rollback or unknown commit outcome performs no timer work. Shutdown or a mutation veto (`NoWrite`) throws
`FailedPreconditionException` for explicit schedule writes, leaving caller inputs and existing
timers untouched, while stale or stopped candidates read during recovery are skipped. A vetoed
required pending cancellation/create aborts the transaction. Public `ScheduleJobRequest<TJob>` and
`UnscheduleJobRequest` carry no unit of work; callers that must commit or roll back schedule
changes with an outer transaction (such as Flow timer catches) enlist through
`IScheduleTransaction<TJob, TExecution, IUnitOfWork>`, which joins the job repository and execution
store into the caller's transaction and defers timer refresh and lifecycle notifications to commit
sinks. `IScheduleTransaction` resolves the execution store from the caller's scope; commands
that own their transaction resolve it from the message execution scope. The default repository
execution store is fresh for each write, including successive units of work in the same caller
scope. Host-provided stores keep their registered lifetime.
`IOperationService.CancelAsync(operation, parent, ct)` captures message context from
the calling `AdviceContext` when invoked by `CancelOperationHandler`.
Timer entries capture their cancellation token while installed, allowing stop/replacement to dispose
the source before timer startup without accessing a disposed source. Facades and handler-owned
dispatch scopes use `CreateAsyncScope`, including async-only scoped dispatchers.

Owned schedule and unschedule commands retry `AbortedException` only when the
write is known not to have persisted or the unit of work confirmed rollback. Operations enlisted
through `IScheduleTransaction` leave commit, rollback, and retry ownership to the caller. An
unknown commit outcome is not a confirmed rollback.

## Restart durability

Durability is based on `SchemataJobExecution`, not a captured delegate. A pending execution has a stable `JobKey` and optional `ArgsJson`. After a restart, `SchedulingInitializer` repopulates the registry, `DefaultScheduler` re-arms active schedules, and `JobExecutionDispatcher` drains due pending rows. The dispatcher resolves the job type by key and rebuilds the `JobContext` from the execution row.

A scheduled `Running` row with an expired lease is reclaimed at the same execution UID. A staged
envelope takes the settlement-only path. Inline `Running` rows with expired leases fail without
replay. Live inline leases and lease-less rows are left unchanged.

For scheduled leases, the dispatcher passes the saved message snapshot to the current scope's
`IMessageExecutionScopeFactory`. Lease scopes, including renewal and settlement recovery,
restore the returned context. The default factory preserves the snapshot; the Tenancy Messaging
bridge substitutes only its tenant marker using the current container.

## Scaling out

The built-in scheduler is a single-node timer owner. Running more than one `DefaultScheduler` against the same store can arm duplicate timers, so hosts should run one scheduler instance for a given schedule set.

Execution can scale horizontally through concurrency-token claims and renewable leases. The shared
`JobExecutionLease` owner starts immediately after claim, covering execution-scope restoration, advisors,
observers, and the body. Renewal rejection or failure cancels work; an independent expiry timer stops
work even when renewal is still awaiting confirmation. Failures propagate after ownership stops.
Renewal and terminal writes are serialized for the claimant's row. Dispatch failures retain the
normal 30-second pacing, and due-row signals can wake that wait.

Cancellation remains cooperative. A body that ignores its token can continue effects after ownership
expires, and a process pause can delay cancellation observation. Leases provide a supported live-host
ownership boundary, not exactly-once side effects or preemption. Consumers must make replayable work
idempotent where effects can precede a failed settlement.

### Retry and idempotency

Job-body failures requeue with the registration's linear backoff while attempts remain and settle
`Failed` at `MaxAttempts`. An unrelated `OperationCanceledException` follows this ordinary failure
path; actual host or execution-token cancellation leaves scheduled ownership for expiry recovery.
Terminal failures remain terminal until an explicit new trigger or schedule.

## Extension points

- Subclass `SchemataJob` to add domain columns, then keep the scheduler's required columns intact.
- Implement `IScheduleDefinition` and extend `ScheduleDefinitionMapper` for custom schedule kinds.
- Implement `IScheduledJobKeyResolver` for closed-generic or runtime-keyed jobs.
- The registry accepts idempotent key/type registrations and rejects either a second type for a key
  or a second key for a type. Both lookup directions retain the accepted inverse mapping.

Ownership implementation: `src/Schemata.Scheduling.Foundation/JobExecutionLease.cs`,
`Runtime/ActiveExecutionRegistry.cs`, `JobExecutionDispatcher.cs`, `DefaultOperationService.cs`, and
`src/Schemata.Scheduling.Foundation/Repository/RepositoryJobExecutionStore.cs`.

An alternate `IScheduler` backend can own cross-instance timer clustering.

## Caveats

- `SchemataJobExecution` rows are never auto-purged. Run a cleanup job or retention policy to bound growth.
- `SchemataJob` and `SchemataJobExecution` both enforce concurrency tokens. Scale execution with dispatchers, not duplicate in-memory schedulers.
- Operation cancellation settles the selected pending or running execution. A confirmed winner
  signals its local UID, then retires or rearms the timer it owns. Rollback, a lost transition and
  unknown commit outcomes do not signal, retire, rearm, or notify. A manual trigger or `Run`
  leaves the associated recurring occurrence alone. Remote bodies observe the changed stamp on
  the next renewal. See [cancelling a running execution](jobs.md#cancelling-a-running-execution).
- `IRepository<SchemataJob>` and `IRepository<SchemataJobExecution>` are required registrations. The scheduler, dispatcher, and initializer resolve them with `GetRequiredService`; a missing registration throws rather than degrading to an in-memory-only mode.

## See also

- [Overview](overview.md)
- [Triggers](triggers.md)
- [Jobs](jobs.md)
- [Event Integration](event-integration.md)
