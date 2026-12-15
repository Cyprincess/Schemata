# Flow scheduling integration

`Schemata.Flow.Scheduling` maintains scheduler registrations for intermediate and boundary timer catches. A firing advances Flow only if the registration is still active and has the same schedule version as the firing execution.

## Where the code lives

| Responsibility | Source |
| --- | --- |
| Feature and catch arming | `src/Schemata.Flow.Scheduling/Features/SchemataFlowSchedulingFeature.cs`, `Handlers/FlowTimerCatchHandler.cs` in the same package |
| Schedule conversion and wake-up | `src/Schemata.Flow.Scheduling/Runtime/TimerDefinitionConverter.cs`, `Runtime/FlowTimerJob.cs` in the same package |
| Schedule persistence | `src/Schemata.Scheduling.Foundation/Handlers/DefaultScheduleJobHandler.cs`, `Handlers/DefaultUnscheduleJobHandler.cs` in the same package |
| Flow transition orchestration | `src/Schemata.Flow.Foundation/Handlers/FlowHandlerSupport.cs` |

## Activation

Select a [Flow engine](overview.md#startup) and add `.UseScheduling()` on the Flow builder. Configure the scheduler and its execution store as shown in the [timer recipe](../../cookbook/flow-with-timers.md). The bridge registers a scoped `IFlowCatchHandler` and the closed `FlowTimerJob<TJob>` for the host's selected job type.

## Catch arming

`FlowTimerCatchHandler<TJob, TExecution>` claims `Timer`. It handles a waiting intermediate catch, the outgoing timer branches of a waiting event-based gateway, and boundary timers on an active host activity. It removes timers for waits or hosts the token has left. It walks the complete element graph, including nested subprocesses.

The bridge uses `SchemataJob.Key = flow-{processLeaf}-{elementName}-{tokenLeaf}` as the schedule slot. The dispatch `JobKey` comes from `IScheduledJobRegistry`; the job declares `schemata.flow.timer`. Resource `Name` comes from the application's repository naming advisor. `Subject` is the process canonical name. The job variables are `processName` and `tokenName` (both canonical names), `elementName`, and `timerDef` (serialized timer definition).

To remove a timer, the handler finds its schedule slot and dispatches `UnscheduleJobRequest` with the row's canonical name. To arm a timer, it dispatches `ScheduleJobRequest<TJob>` with the variables and `ReplaceVariables: true`. Both commands receive the Flow unit of work. With the default repository-backed handlers, job and pending-execution writes join that unit of work; timer refresh and scheduling notifications are commit sinks. The repositories must support joining that unit of work. This is not a separate scheduler commit that survives Flow rollback.

## Schedule conversion

| `TimerType` | Input | Schedule |
| --- | --- | --- |
| `Date` | Invariant `DateTime.Parse` input with `DateTimeStyles.RoundtripKind`; use an explicit UTC instant | One-time |
| `Duration` | XML duration parsed by `XmlConvert.ToTimeSpan`, e.g. `PT30M` | One-time, relative to the conversion clock |
| `Cycle` | [Cron expression](../scheduling/triggers.md#cronschedule) | Recurring while the registration remains active |

`OnTimer(TimeSpan)` creates a duration catch. A cycle registration does not keep firing after the process leaves its catch; that transition unschedules the registration. Model a new wait to arm the timer again.

## Timer firing

`FlowTimerJob<TJob>` reads the four variables and opens an asynchronous scope. It finds the registration by `JobContext.Job` (the job canonical name) and requires an `Active` row and a nonempty execution `ScheduleVersion` equal to the row's current version. A missing, paused, or superseded registration fails with `FLOW_TIMER_STALE_FIRING` before dispatch. Required variable absence fails with `FLOW_TIMER_MISSING_VARIABLE`.

The job sends `RunEventRequest` with the process, token and timer definition, a null payload and no synthesized caller. The default handler resolves the persisted instance's keyed engine and advances the addressed token through the ordinary Flow transition path. The engine still checks whether the token can accept the trigger.

## Extension points

Use [catch handlers](runtime.md#iflowcatchhandler) to provide timer infrastructure and [transition advisors](runtime.md#iflowtransitionadvisor) to apply policy without owning that infrastructure.

## Caveats

An unhandled timer catch fails before the process can enter the waiting state. When the bridge is installed but its scheduler cannot be resolved, catch arming fails with `FLOW_TIMER_REQUIRES_SCHEDULING`.

## See also

- [Flow with timers](../../cookbook/flow-with-timers.md)
- [Scheduling jobs and keys](../scheduling/jobs.md#stable-job-keys)
- [Scheduling persistence](../scheduling/persistence.md)
