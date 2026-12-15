# Scheduling

Run a recurring background job in the Student app. Start with the persistence setup in [Getting Started](getting-started.md); follow [Event Bus](event-bus.md) first if you want to publish job lifecycle events.

## Add the package

```shell
dotnet add package --prerelease Schemata.Scheduling.Foundation
```

Configure your persistence provider and resource naming advisor for `SchemataJob` and `SchemataJobExecution`. These are the persisted schedule and occurrence, respectively.

## Create the job

Create `StudentReportJob.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Scheduling.Skeleton;

public sealed class StudentReportJob : IScheduledJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        Console.WriteLine($"[{DateTime.UtcNow:u}] Running student report...");
        return Task.CompletedTask;
    }
}
```

The dispatcher resolves the job from DI for each fire. `JobContext.Job` contains the originating job's canonical name. Use `JobContext.Variables` to read the execution's configured values.

## Enable scheduling

Install the repository-backed execution store before building the host. Register the job in your Schemata configuration:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddSchemataSchedulingRepositoryStore();
builder.UseSchemata(schema => {
    schema.UseScheduling().WithJob<StudentReportJob>("*/5 * * * *");
});
```

This fires every five minutes in UTC. `WithJob<T>(string)` supplies a `CronSchedule`, which computes occurrences with Cronos's standard format (`minute hour day-of-month month day-of-week`). The wrapper does not select the six-field format. Use a [periodic or one-time schedule](../documents/scheduling/triggers.md) when your job needs a different cadence.

The scheduler writes a pending execution for the next fire. Configured jobs use `registration:{jobKey}` as their schedule slot; `JobKey` resolves the executable type and the resource name is independent. See [stable job keys](../documents/scheduling/jobs.md#stable-job-keys) for the resolution rules.

## Verify

Start the host:

```shell
dotnet run
```

After the next five-minute boundary, look for `Running student report...` in the console. In the repository, the fired execution settles as `Succeeded` and the recurring job advances to another due occurrence. An observer receives the terminal notification after settlement.

For a shorter local check, replace the cron registration with `.WithJob<StudentReportJob>(new PeriodicSchedule(TimeSpan.FromSeconds(30)))`. Import `System` and `Schemata.Scheduling.Skeleton` in the host file for this variant.

## Next steps

- [Cron jobs](../cookbook/cron-jobs.md): choose a missed-fire policy and observe execution outcomes.
- [Flow with timers](../cookbook/flow-with-timers.md): resume a process using a scheduled fire.

## See also

- [Scheduling overview](../documents/scheduling/overview.md)
- [Scheduling jobs](../documents/scheduling/jobs.md)
- [Scheduling event integration](../documents/scheduling/event-integration.md)
