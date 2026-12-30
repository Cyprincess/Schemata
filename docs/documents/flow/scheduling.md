# Flow scheduling integration

`Schemata.Flow.Scheduling` maintains scheduler registrations for intermediate and boundary timer catches. A firing advances Flow only if the registration is still active and has the same schedule version as the firing execution.

## Where the code lives

| Responsibility | Source |
| --- | --- |
| Feature and catch arming | `src/Schemata.Flow.Scheduling/Features/SchemataFlowSchedulingFeature.cs`, `Handlers/FlowTimerCatchHandler.cs` in the same package |
| Schedule conversion and wake-up | `src/Schemata.Flow.Scheduling/Runtime/TimerDefinitionConverter.cs`, `Runtime/FlowTimerJob.cs`, `Runtime/FlowTimerRegistration.cs` in the same package |
| Schedule persistence | `src/Schemata.Scheduling.Foundation/Runtime/ScheduleTransaction.cs`, `Handlers/DefaultScheduleJobHandler.cs`, `Handlers/DefaultUnscheduleJobHandler.cs` in the same package |
| Flow transition orchestration | `src/Schemata.Flow.Foundation/Commands/RunTimerRequest.cs`, `Handlers/DefaultRunTimerHandler.cs`, `Handlers/FlowHandlerSupport.cs` |

## Activation

Select a [Flow engine](overview.md#startup) and add `.UseScheduling()` on the Flow builder. Configure the scheduler and its execution store as shown in the [timer recipe](../../cookbook/flow-with-timers.md). The bridge registers a scoped `IFlowCatchHandler` and the closed `FlowTimerJob<TJob>` for the host's selected job type.

## Catch arming

`FlowTimerCatchHandler<TJob, TExecution>` claims `Timer`. It handles a waiting intermediate catch, the outgoing timer branches of a waiting event-based gateway, and boundary timers on an active host activity. It removes timers for waits or hosts the token has left. It walks the complete element graph, including nested subprocesses.

The bridge uses a deterministic SHA-256 slot key (`flow-{hash}`) derived from `(processCanonicalName, tokenCanonicalName, elementName)` as `SchemataJob.Key`. The dispatch `JobKey` comes from `IScheduledJobRegistry`; the job declares `schemata.flow.timer`. Resource `Name` comes from the application's repository naming advisor. `Subject` is the process canonical name. The job variables are `processName` and `tokenName` (both canonical names), `elementName`, and `timerDef` (serialized timer definition).

To remove or arm a timer, the handler uses the registered `IScheduleTransaction<TJob, TExecution, IUnitOfWork>` participant with the Flow transition's `IUnitOfWork`: unscheduling looks up the slot without cache and calls `UnscheduleAsync`, and arming calls `ScheduleAsync` with `replaceVariables: true`. While a token stays on the same wait or active boundary host without leaving and re-entering, the existing registration and its generation are preserved so recurring schedules advance naturally. Job and pending-execution writes join the Flow unit of work, and timer refresh and scheduling notifications are registered as commit sinks. The repositories must support joining that unit of work. This is not a separate scheduler commit that survives Flow rollback.

## Schedule conversion

| `TimerType` | Input | Schedule |
| --- | --- | --- |
| `Date` | Invariant `DateTime.Parse` input with `DateTimeStyles.RoundtripKind`; use an explicit UTC instant | One-time |
| `Duration` | XML duration parsed by `XmlConvert.ToTimeSpan`, e.g. `PT30M` | One-time, relative to the conversion clock |
| `Cycle` | [Cron expression](../scheduling/triggers.md#cronschedule) | Recurring while the registration remains active |

`OnTimer(TimeSpan)` creates a duration catch. A cycle registration does not keep firing after the process leaves its catch; that transition unschedules the registration. Model a new wait to arm the timer again.

## Timer firing

`FlowTimerJob<TJob>` runs in the restored execution scope (`AdviceContext`) supplied by Scheduling. It requires a scheduled occurrence (`OccurrenceTime` non-null) with non-empty `Uid` and `ScheduleVersion` on `JobContext.Execution`, rejecting manual `:run` or trigger invocations that have no occurrence with `FLOW_TIMER_STALE_FIRING`, even when they use the original binding variables. It preflights the four binding variables against the persisted `Active` job row (canonical name, `Subject`, `JobKey`, slot key, `ScheduleVersion`, and binding variables) without using the cache. Missing required variables fail with `FLOW_TIMER_MISSING_VARIABLE`.

The job calls `IRequestExecutor.ExecuteAsync` for `RunTimerRequest`, passing Scheduling's parent
`AdviceContext`. Inside the joined serializable Flow transaction, `FlowHandlerSupport` reloads
the process, tokens, and timer registration without cache. It uses the process's pinned definition
version and requires one live match for the bound token and graph element with the same timer name,
kind, and time expression. A same-named timer on a sibling element cannot satisfy that binding.
When timers compete at one gateway, only the winning catch runs; sibling jobs are unscheduled when
the token leaves the wait.

Flow checks `SchemataProcessTransition.TimerExecutionUid` for duplicate delivery of the same occurrence. A duplicate occurrence UID returns without re-entering the engine or writing another transition. An accepted occurrence under the same generation stamps `TimerExecutionUid` on its first advancing transition, requiring the write to be `Applied`. `TimerExecutionUid` stays off HTTP and gRPC surfaces.

If the timer catch's own guard refuses the occurrence, the scheduler settles it successfully and the Flow wait stays unchanged. This leaves sibling registrations intact. A refusal propagated from a procedure's nested Flow operation is an execution failure of the timer job.

## Extension points

Use [catch handlers](runtime.md#iflowcatchhandler) to provide timer infrastructure and [transition advisors](runtime.md#iflowtransitionadvisor) to apply policy without owning that infrastructure.

## Caveats

An unhandled timer catch fails before the process can enter the waiting state. When the bridge is installed but its scheduler cannot be resolved, catch arming fails with `FLOW_TIMER_REQUIRES_SCHEDULING`.

## See also

- [Flow with timers](../../cookbook/flow-with-timers.md)
- [Scheduling jobs and keys](../scheduling/jobs.md#stable-job-keys)
- [Scheduling persistence](../scheduling/persistence.md)
