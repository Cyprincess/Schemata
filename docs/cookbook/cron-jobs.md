# Cron jobs

## What you'll build

Register a weekday job, choose what to do with missed occurrences after a restart, and observe the outcome of a fire.

## Prerequisites

- `Schemata.Scheduling.Foundation` and the repository execution store from the [Scheduling guide](../guides/scheduling.md).
- Repositories and consumer name generation for `SchemataJob` and `SchemataJobExecution`.

## Step 1: Implement the job

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

[ScheduledJob("reports.daily")]
public sealed class ReportJob(ILogger<ReportJob> logger) : IScheduledJob
{
    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct)
    {
        logger.LogInformation("Generating report at {Now}", DateTime.UtcNow);
        return Task.CompletedTask;
    }
}
```

The attribute pins the dispatch key for this host's default registry, when no custom resolver supplies another key. `JobContext.Job` holds the scheduled job's canonical name; it is distinct from both the dispatch key and the configured schedule slot.

## Step 2: Register the weekday schedule

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddSchemataSchedulingRepositoryStore();
builder.UseSchemata(schema => {
    schema.UseScheduling().WithJob<ReportJob>("0 8 * * 1-5");
});
```

This schedules 08:00 UTC Monday through Friday. The scheduler uses the default five-field Cronos parser when computing the next occurrence. At startup, look for `Key = registration:reports.daily`, `JobKey = reports.daily` and an `Active` row with the next occurrence in `NextRunTime`. The row's resource `Name` comes from your naming advisor.

## Step 3: Choose a missed-fire policy

Set the policy before building the host:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Scheduling.Skeleton;

builder.Services.Configure<SchemataSchedulingOptions>(options => {
    options.MissedFirePolicy = MissedFirePolicy.FireOnce;
});
```

| Policy | Effect on replayable recurring schedules |
| --- | --- |
| `Skip` | Walk overdue occurrences toward the first future occurrence without materializing each skipped fire. |
| `FireOnce` (default) | Select the latest missed occurrence reached by the bounded walk. |
| `FireAll` | Materialize the oldest missed occurrence; settlement advances to the next occurrence until the replay cap is reached. |

The policy acts on overdue recurring rows with `Replay` enabled. See [missed-fire policy](../documents/scheduling/triggers.md#missed-fire-policy) for walk limits and restart behavior.

## Step 4: Try a shorter interval

For local verification, replace the `WithJob` call from Step 2 inside the same configuration block:

```csharp
schema.UseScheduling()
      .WithJob<ReportJob>(new PeriodicSchedule(TimeSpan.FromSeconds(30)));
```

The block needs `using System;` and `using Schemata.Scheduling.Skeleton;`. A `PeriodicSchedule` repeats; passing a `TimeSpan` directly instead schedules one fire relative to registration time.

## Step 5: Verify a fire and its outcome

Run the host and look for the report log after the due time. Check that the execution reaches `Succeeded` and the recurring job advances to its next due occurrence. To publish lifecycle notifications, add `Schemata.Scheduling.Event`, then append `.UseEvent()` to the scheduler registration. Configure the [event bus](../guides/event-bus.md) before relying on delivery. A successful execution can publish `JobCompleted` after settlement.

Execution advisors return `Handle` to settle `Skipped` or `Block` to settle `Blocked` without invoking the job body. Lifecycle observers receive those terminal notifications but cannot return a gating decision. See [job execution and settlement](../documents/scheduling/jobs.md#execution-flow).

## Common pitfalls

- **The cron settings use UTC.** Supply five fields (`minute hour day-of-month month day-of-week`); a six-field seconds expression is invalid in this wrapper. For a sub-minute interval, use `PeriodicSchedule`.
- **Missed-fire replay is work.** A high-frequency job that has been offline may have many missed occurrences. Choose `Skip` or `FireOnce` unless each missed fire has business value.
- **Keys serve different roles.** `Key` identifies a schedule slot, `JobKey` identifies the job type, and resource identity comes from the repository. Keep dispatch keys stable while unprocessed executions refer to them.
- **Cancelling one fire is different from pausing the schedule.** Cancel the operation to stop that execution; use `IScheduler.UnscheduleAsync` to pause the slot and cancel its pending occurrences. See [Scheduling persistence](../documents/scheduling/persistence.md#row-writers-and-lock-order).

## See also

- [Scheduling triggers](../documents/scheduling/triggers.md)
- [Scheduling jobs](../documents/scheduling/jobs.md)
- [Scheduling event integration](../documents/scheduling/event-integration.md)
