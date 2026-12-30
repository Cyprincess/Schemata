# Scheduling triggers

A trigger defines when a job fires. Three schedule kinds ship: cron (recurring, calendar-based),
periodic (recurring, fixed interval), and one-time. All three implement
`Schemata.Scheduling.Skeleton.IScheduleDefinition` and round-trip through `SchemataJob` columns so the
scheduler can reconstruct them after a restart.

## Where the code lives

| Package                          | Key files                                                                                                                                                                                                  |
| -------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Skeleton`   | `IScheduleDefinition.cs`, `CronSchedule.cs`, `PeriodicSchedule.cs`, `OneTimeSchedule.cs`, `ScheduleDefinitionMapper.cs`, `MissedFirePolicy.cs`, `SchemataSchedulingOptions.cs`, `Entities/ScheduleType.cs` |
| `Schemata.Scheduling.Foundation` | `Handlers/DefaultScheduleJobHandler.cs`, `Settlement/MissedFireWindow.cs`, `Settlement/JobSettlement.cs` |

## IScheduleDefinition

```csharp
public interface IScheduleDefinition
{
    bool      IsRecurring { get; }
    DateTime? GetNextRunTime(DateTime from);
}
```

`GetNextRunTime` returns the next fire time strictly after `from`, or `null` when no future
occurrence exists.

## CronSchedule

```csharp
public sealed class CronSchedule : IScheduleDefinition
{
    public CronSchedule(string expression) { Expression = expression; }
    public string Expression  { get; }
    public bool   IsRecurring => true;

    public DateTime? GetNextRunTime(DateTime from) {
        var expr = CronExpression.Parse(Expression);
        return expr.GetNextOccurrence(from, TimeZoneInfo.Utc);
    }
}
```

`GetNextRunTime` parses with [Cronos](https://github.com/HangfireIO/Cronos/tree/v0.13.0)'s default
five-field format (`minute hour day-of-month month day-of-week`) and computes occurrences in UTC.
The wrapper does not request six-field parsing. Cronos accepts `?` as a synonym of `*`; a
six-field expression remains invalid regardless of its wildcard spelling. Use `PeriodicSchedule`
for fixed sub-minute intervals.

```csharp
schema.UseScheduling()
      .WithJob<ReportJob>("*/5 * * * *");  // every 5 minutes
```

## PeriodicSchedule

```csharp
public sealed class PeriodicSchedule : IScheduleDefinition
{
    public PeriodicSchedule(TimeSpan interval, DateTime? startTime = null);
    public TimeSpan  Interval  { get; }
    public DateTime? StartTime { get; }
    public bool      IsRecurring => true;
}
```

The constructor throws `ArgumentOutOfRangeException` for a non-positive interval and normalizes
`startTime` to UTC. `GetNextRunTime` aligns to the interval grid anchored at `StartTime` (or `from`
when `StartTime` is null), so the schedule stays on the grid even after a delayed fire. The interval
and anchor persist as `IntervalTicks` and `AnchorTime` on the job row.

`SchedulingBuilder` has no direct periodic overload; pass a `PeriodicSchedule` through the
`IScheduleDefinition` overload:

```csharp
schema.UseScheduling()
      .WithJob<HeartbeatJob>(new PeriodicSchedule(TimeSpan.FromSeconds(30)));
```

## OneTimeSchedule

```csharp
public sealed class OneTimeSchedule : IScheduleDefinition
{
    public OneTimeSchedule(DateTime runTime) { RunTime = runTime; }
    public DateTime RunTime     { get; }
    public bool     IsRecurring => false;

    public DateTime? GetNextRunTime(DateTime from) => RunTime > from ? RunTime : null;
}
```

A one-time schedule has no successor. Terminal [settlement](persistence.md#advancing-nextruntime)
retires its timer; only an explicit unschedule pauses the registration.
The `SchedulingBuilder` `DateTime` overload schedules at an absolute UTC time; the `TimeSpan` overload
schedules a single fire at `UtcNow + delay` (it is one-time, not recurring):

```csharp
schema.UseScheduling()
      .WithJob<MigrationJob>(DateTime.UtcNow.AddMinutes(5));  // absolute
schema.UseScheduling()
      .WithJob<MigrationJob>(TimeSpan.FromMinutes(5));        // UtcNow + 5 minutes, fires once
```

## ScheduleDefinitionMapper

`ScheduleDefinitionMapper` converts between `IScheduleDefinition` and `SchemataJob` columns:

```csharp
ScheduleDefinitionMapper.ApplyToJob(schedule, job);      // write schedule onto the row
IScheduleDefinition schedule = ScheduleDefinitionMapper.ToDefinition(job);  // read it back
```

`ApplyToJob` sets `ScheduleType`, `NextRunTime`, and the kind-specific fields (`IntervalTicks` +
`AnchorTime` for periodic, `CronExpression` for cron), clearing the others. `ToDefinition`
reconstructs the matching `IScheduleDefinition`. `DefaultScheduler` uses this round-trip to advance
`NextRunTime` after each fire.

## Missed-fire policy

The schedule handler and settlement owner share `MissedFireWindow`. Policy normalization applies
to overdue or due-now cron and periodic rows with `Replay` enabled. Direct one-shot triggers
use the requested due time (or the current time) instead of that normalization.

| Policy | Occurrence selected |
| --- | --- |
| `Skip` | Walk from the requested occurrence toward the first future one. |
| `FireOnce` (default) | Walk toward the latest occurrence at or before the current time. |
| `FireAll` | Keep the oldest requested occurrence; settlement moves to the next one. When the replay counter reaches its cap, walk past the missed window. |

The walks are bounded by `MaxMissedWalk` (100,000 by default); a walk that exhausts its limit
can still leave an overdue occurrence. `FireAll` is intended for schedules where each occurrence
has independent value. Startup arms occurrences; job bodies run in the dispatcher.

## Extension points

- The builder accepts an `IScheduleDefinition`, but the built-in mapper persists only the three
  supported kinds. A different scheduler implementation must own any additional durable format.

## Caveats

- Invalid cron syntax is rejected when the next occurrence is computed, not when
  `new CronSchedule(...)` stores the expression.
- Cron occurrences are computed against `TimeZoneInfo.Utc`. A cron string meant for a local time zone
  stores the wrong `NextRunTime`.
- A one-time job becomes `Completed` after a succeeded, blocked or skipped execution, or `Failed`
  after a terminal execution failure. Settlement retains its schedule row.

## See also

- [Overview](overview.md)
- [Jobs](jobs.md)
- [Persistence](persistence.md)
