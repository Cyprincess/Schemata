# Scheduling event integration

`Schemata.Scheduling.Event` bridges the scheduler to the event bus. `EventPublishingJobLifecycleObserver`
implements `IJobLifecycleObserver` and publishes configured schedule and execution notifications
through `IEventBus`. Each notification reports a specific stage; see
[observation timing](#observation-timing) and [job lifecycle observers](jobs.md#ijoblifecycleobserver).
Per-job behavior comes from `SchemataSchedulingEventOptions`, then a `[PublishEvent]` attribute, then
a global default.

## Where the code lives

| Package                     | Key files                                                                                                                                                                                                                                                                                                                                                                                                                            |
| --------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Event` | `Features/SchemataSchedulingEventFeature.cs`, `Runtime/EventPublishingJobLifecycleObserver.cs`, `SchemataSchedulingEventOptions.cs`, `JobEventConfiguration.cs`, `Attributes/PublishEventAttribute.cs`, `Events/JobScheduled.cs`, `Events/JobUnscheduled.cs`, `Events/JobTriggered.cs`, `Events/JobCompleted.cs`, `Events/JobFailed.cs`, `Events/JobBlocked.cs`, `Events/JobSkipped.cs`, `Extensions/SchedulingEventBuilderExtensions.cs`, `Extensions/SchedulingBuilderEventExtensions.cs` |

## Activation

```csharp
using Microsoft.AspNetCore.Builder;

builder.UseSchemata(schema => {
    schema.UseScheduling()
          .WithJob<ReportJob>("*/5 * * * *")
          .UseEvent();
});
```

`UseEvent()` on `SchedulingBuilder` adds `SchemataSchedulingEventFeature` (Priority
`SchemataSchedulingFeature.DefaultPriority + 100_000` = 460,100,000). The feature declares
`[DependsOn<SchemataSchedulingFeature>]` and `[DependsOn<SchemataEventFeature>]`, so both are pulled
in if not already present. Repeated installation registers `EventPublishingJobLifecycleObserver` once
(`TryAddEnumerable`) and emits one notification per lifecycle event. `UseEvent()` does not select an
event producer transport, start a queue, or install repository subscriptions. Pass an
`Action<SchemataSchedulingEventOptions>` to configure defaults and per-job overrides.

## Feature registration

`SchemataSchedulingEventFeature.ConfigureServices` registers:

1. `EventPublishingJobLifecycleObserver` as a scoped `IJobLifecycleObserver` (`TryAddEnumerable`).
2. Wire names for the seven lifecycle event types in `EventTypeRegistryConfiguration`:

| Event            | Wire name                             |
| ---------------- | ------------------------------------- |
| `JobScheduled`   | `schemata/scheduling/job.scheduled`   |
| `JobUnscheduled` | `schemata/scheduling/job.unscheduled` |
| `JobTriggered`   | `schemata/scheduling/job.triggered`   |
| `JobCompleted`   | `schemata/scheduling/job.completed`   |
| `JobFailed`      | `schemata/scheduling/job.failed`      |
| `JobBlocked`     | `schemata/scheduling/job.blocked`     |
| `JobSkipped`     | `schemata/scheduling/job.skipped`     |

## EventPublishingJobLifecycleObserver

Each hook resolves the per-job configuration (see [Configuration resolution](#configuration-resolution))
and a publish gate before acting:

- `OnScheduledAsync` — publishes `JobScheduled` unless the gate is `Block`.
- `OnUnscheduledAsync` — publishes `JobUnscheduled` unless the gate is `Block`.
- `OnTriggeredAsync` — publishes `JobTriggered` unless the gate is `Block`.
- `OnBlockedAsync` — publishes `JobBlocked` unless the gate is `Block`.
- `OnSkippedAsync` — publishes `JobSkipped` unless the gate is `Block`.
- `OnSucceededAsync` — publishes `JobCompleted` unless the gate is `Block`.
- `OnFailedAsync` — publishes `JobFailed` unless the gate is `Block`.

## Observation timing

- **After commit:** `JobScheduled` and `JobUnscheduled` report the persisted schedule change.
  `JobScheduled` also reports recovery and the next occurrence when a recurring schedule is rearmed.
- **Before the body:** `JobTriggered` runs after the execution claim, when execution advisors return
  `Continue`. An exception from this observer fails the claimed execution before the body runs.
- **After settlement:** `JobCompleted`, `JobFailed`, `JobBlocked`, and `JobSkipped` report terminal outcomes.
  If recovery finds a [settlement envelope](persistence.md#advancing-nextruntime), it can report the
  terminal outcome without another `JobTriggered` or body invocation.

The publish gate controls notifications. Execution advisors own the decision to run the body:
`Continue` proceeds to trigger observation, `Block` settles `Blocked`, and `Handle` settles `Skipped`.
Schedule and terminal observers run after their corresponding writes; publication failure does not
undo those writes. See [Event providers](../event/providers.md) for transport completion semantics.

## Configuration resolution

`EventPublishingJobLifecycleObserver` resolves per-job configuration by `JobKey` → registered type,
in priority order:

1. `SchemataSchedulingEventOptions.Jobs[jobType]` — explicit per-type registration.
2. `[PublishEvent]` on the job class.
3. `SchemataSchedulingEventOptions.DefaultPublishEventResult` — the global default
   (`AdviseResult.Continue`).

A job whose `JobKey` does not resolve to a registered type falls back to the global default.

### PublishEventAttribute

```csharp
[AttributeUsage(AttributeTargets.Class)]
public sealed class PublishEventAttribute : Attribute
{
    public PublishEventAttribute(AdviseResult result = AdviseResult.Continue);

    public AdviseResult Result { get; }
}
```

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Event.Attributes;
using Schemata.Scheduling.Skeleton;

[PublishEvent(AdviseResult.Block)]
public sealed class QuietJob : IScheduledJob
{
    public Task ExecuteAsync(JobContext context, AdviceContext advice, CancellationToken ct) => Task.CompletedTask;
}
```

### Per-job override on the builder

`WithEventPublishing<T>` writes the same configuration without an attribute:

```csharp
schema.UseScheduling()
      .WithJob<QuietJob>("*/5 * * * *")
      .UseEvent()
      .WithEventPublishing<QuietJob>(AdviseResult.Block);
```

### SchemataSchedulingEventOptions

```csharp
public class SchemataSchedulingEventOptions
{
    public AdviseResult DefaultPublishEventResult { get; set; } = AdviseResult.Continue;
    public Dictionary<Type, JobEventConfiguration> Jobs { get; } = new();
}

public sealed class JobEventConfiguration
{
    public AdviseResult Result { get; set; } = AdviseResult.Continue;
}
```

```csharp
schema.UseScheduling()
      .WithJob<QuietJob>("*/5 * * * *")
      .UseEvent(options => {
          options.Jobs[typeof(QuietJob)] = new() { Result = AdviseResult.Block };
      });
```

## Lifecycle event types

Every lifecycle event implements `IEvent` and carries the job's canonical name in `Job` and the typed
variable dictionary in `Variables`:

```csharp
public sealed class JobScheduled : IEvent
{
    public string?                              Job         { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables   { get; init; }
    public DateTime                             ScheduledAt { get; init; }
}

public sealed class JobUnscheduled : IEvent
{
    public string?  Job           { get; init; }
    public DateTime UnscheduledAt { get; init; }
}

public sealed class JobTriggered : IEvent
{
    public string?                              Job       { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables { get; init; }
}

public sealed class JobCompleted : IEvent
{
    public string?                              Job         { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables   { get; init; }
    public DateTime                             CompletedAt { get; init; }
}

public sealed class JobFailed : IEvent
{
    public string?                              Job       { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables { get; init; }
    public DateTime                             FailedAt  { get; init; }
    public string?                              Error     { get; init; }
}

public sealed class JobBlocked : IEvent
{
    public string?                              Job       { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables { get; init; }
    public DateTime                             BlockedAt { get; init; }
}

public sealed class JobSkipped : IEvent
{
    public string?                              Job       { get; init; }
    public IReadOnlyDictionary<string, string?>? Variables { get; init; }
    public DateTime                             SkippedAt { get; init; }
}
```

`JobBlocked` fires when an execution advisor returns `Block` (the execution row records `Blocked`);
`JobSkipped` fires when an advisor returns `Handle` (the row records `Skipped`).

## Extension points

- Implement `IJobLifecycleObserver` (`TryAddEnumerable`) to add custom behavior alongside
  `EventPublishingJobLifecycleObserver`.
- Use `SchemataSchedulingEventOptions.Jobs` or `WithEventPublishing<T>` to configure per-job behavior
  without touching the job class.
- Use `[PublishEvent]` for self-contained per-job configuration.

## Caveats

- Local static `IEventHandler<T>` handlers route by runtime event type without requiring wire-name
  registration. The seven wire names registered by `SchemataSchedulingEventFeature` in
  `IEventTypeRegistry` are available to RabbitMQ and dynamic subscription matching. See [Event overview](../event/overview.md#stable-wire-names).
- Installing `UseEvent()` on `SchedulingBuilder` does not select a producer transport (`UseInProcess`
  or `UseRabbitMq`) or enable repository subscriptions. Configure the host’s event producer separately.

## See also
- [Jobs](jobs.md)
- [Overview](overview.md)
- [Event Overview](../event/overview.md)
- [Event Dispatch Pipeline](../event/dispatch-pipeline.md)
