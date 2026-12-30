# Scheduled report

## What you'll build

Run the Student roster every day at 06:00 UTC. Each successful run writes a snapshot, then applies
an age limit of 30 days and a count limit of 90 successful snapshots.

## Prerequisites

- The [Reports guide](../guides/report.md), including its `students` Insight source, Report and
  Scheduling repositories, repository-backed execution store, and naming advisors.
- A development database with at least one Student. Use an empty set of snapshots if you want to
  trace exactly which results the periodic run creates and removes.

## Step 1: Configure the periodic definition

In the existing `UseSchemata` callback, replace the `student-roster` definition and enable periodic
scheduling on the Report builder. Keep the previously configured host `UseScheduling()` call and any
HTTP mappings you use to inspect results.

```csharp
using Microsoft.AspNetCore.Builder;

var reports = schema.UseReport();
reports.Define("student-roster", definition => definition
    .From("students", alias: "student")
    .Select("full_name")
    .Select("age")
    .Periodic(cron: "0 6 * * *")
    .Retain(days: 30, count: 90));
reports.UseScheduling();
```

## Step 2: Verify a scheduled run

Start the application. Find the `SchemataJob` row with `Key = report:student-roster` and
`JobKey = schemata.report.generate`. Its canonical name comes from the application's naming advisor;
the slot key is not the name or URL. During startup, Scheduling's initializer consumes the Report
startup source and passes `student-roster` to the report job as its `report` variable.

After the next fire, check for a snapshot header with `Report = student-roster`,
`RunKind = ReportRunKind.Scheduled`, and `State = SnapshotState.Succeeded`. A nonempty result also
has at least one chunk matching the header's report and snapshot leaf names. If the Report HTTP
mapping is enabled, list the headers at `GET /v1/reports/student-roster/snapshots` and pass the
returned snapshot name to `:read` as in the [Reports guide](../guides/report.md#verify).

## Step 3: Verify count-based retention

In development, temporarily use `.Periodic(cron: "* * * * *")` and `.Retain(days: 30, count: 1)`.
Restart the app and observe two successful scheduled writes. Confirm that a single successful header
remains for `student-roster`, and query the chunks for the first snapshot's report and snapshot leaf
names to confirm they were removed. Restore the daily schedule and desired retention afterward.

## Common pitfalls

- **Enable both scheduling registrations.** `schema.UseScheduling()` installs the Scheduling
  runtime; `reports.UseScheduling()` registers the Report startup source and committed-mutation
  sync bridge. Without `schema.UseScheduling()`, the host starts cleanly without arming periodic
  schedules.
- **Create all tables before hosted services start.** When Scheduling is installed, its startup
  initializer consumes the Report startup source, which also enumerates the database definition
  store even if the report in this recipe is configured in code.
- **Use standard [Cronos syntax](https://github.com/HangfireIO/Cronos#cron-format).** The wrapper
  uses five-field expressions in UTC, without opting into the seconds field.
- **Check retention after a successful write.** Retention, including delayed cleanup of failed and
  cancelled snapshots, requires a retention policy on the definition and runs after a successful
  persisted snapshot. It is not an independent timer.
- **Supply identity explicitly for protected data.** Scheduled generation has no caller principal by
  default; configure the application-owned [generation advisor](../documents/report/generation.md#runasync)
  if your source policy requires one.

## See also

- [Report scheduling](../documents/report/scheduling.md)
- [Report snapshots](../documents/report/snapshots.md)
- [Scheduling](../guides/scheduling.md)
- [Cron jobs](cron-jobs.md)
