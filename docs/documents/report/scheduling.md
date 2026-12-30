# Report scheduling

Report scheduling in `Schemata.Report.Foundation` turns periodic definitions into Scheduler jobs
that persist a snapshot at each fire.

## Where the code lives

- `src/Schemata.Report.Foundation/Features/SchemataReportSchedulingFeature.cs` registers periodic Report services.
- `src/Schemata.Report.Foundation/Runtime/ReportScheduleStartupSource.cs` supplies periodic declarations to Scheduling at startup; `Runtime/ReportSchedule.cs` maps definitions to scheduler slots.
- `src/Schemata.Report.Foundation/Advisors/AdviceReportScheduleSync.cs` reconciles schedules after committed resource mutations when the typed scheduler is installed.

## Enable periodic scheduling

The host Scheduling feature supplies `IScheduler`. Activate periodic Report scheduling with
`UseScheduling()` on the Report builder as well. The [scheduled report recipe](../../cookbook/scheduled-report.md)
sets up the persistent scheduler, repositories, and resource naming policy.

`SchemataReportSchedulingFeature<TReport, TSnapshot, TChunk, TJob, TExecution>` depends on
`SchemataReportFeature<TReport, TSnapshot, TChunk>` and runs after `SchemataSchedulingFeature`
by feature priority (510,300,000). After verifying the selected `(TReport, TSnapshot, TChunk)`
triple, it registers `ReportScheduleStartupSource<TJob, TExecution>` as a scoped
`IScheduleStartupSource<TJob, TExecution>`, `ReportSchedulingRegistration` (carrying both `JobType`
and `SchedulerType`), and `AdviceReportScheduleSync<TReport, TJob, TExecution>` as a scoped
`IResourceMutationCommittedAdvisor<TReport>`. Installing only the Report scheduling bridge without a
host Scheduling runtime starts cleanly without registering a background worker: mutations skip
schedule synchronization without opening the definition store or job repository, and
`ReportLinkContributor` omits the `schedule` link while leaving snapshot `rows` links intact.

## Periodic definitions

`ReportDefinitionBuilder.Periodic` accepts exactly one of a cron expression and a positive interval.
`Retain` accepts a positive age, count, or both.

```csharp
using Microsoft.AspNetCore.Builder;

builder.UseSchemata(schema => {
    schema.UseScheduling();

    var reports = schema.UseReport();
    reports.Define("daily-students", definition => definition
        .From("students", alias: "student")
        .Select("full_name")
        .Periodic(cron: "0 6 * * *")
        .Retain(days: 30, count: 90));
    reports.UseScheduling();
});
```

When the host installs Scheduling, `SchedulingInitializer<TJob, TExecution>` consumes
`ReportScheduleStartupSource<TJob, TExecution>` during `StartAsync`. The source enumerates the
[definition store](definitions.md#definition-sources-and-precedence) lazily and submits each active
periodic projection through the scoped typed scheduler. The default composite also enumerates
the database source, so startup needs the definition repository even for configuration-only
periodic definitions. Report declarations carry the observed job revision, and Report checks the
effective definition again after Scheduling consumes a declaration. Startup observes cleanup
candidates before enumerating definitions. Before pausing an undeclared job, Report checks that the
effective store still does not select that slot and asks Scheduling to pause only the observed
generation. When an active persisted slot already matches the effective definition, Scheduling
preserves its cadence and schedule version across restarts. Independent schedules remain eligible
for Scheduling's normal recovery.

| `ReportScheduleKind` | Required definition value | Scheduler definition |
| --- | --- | --- |
| `Cron` | `CronExpression` | `CronSchedule` |
| `Periodic` | Positive `IntervalTicks` | `PeriodicSchedule` |

Each armed job has schedule-slot `Key = report:{canonical}`: persisted definitions use the report's
canonical name; configuration-only definitions use their public name. Startup and committed changes
use the registered key for the closed report-generation job type (`schemata.report.generate` by
default). If the key changes, startup replaces the pending occurrence in the same slot. The `report`
variable carries the same canonical target for persisted definitions and the public name for
configuration-only definitions. The job's resource `Name` is assigned
by the application's repository add advisor before canonical-name derivation; the slot key does not
determine its public URI. `ReportGenerationJob<TReport, TSnapshot, TChunk>` turns the variable into
`ReportRequest { Name = target, Persist = true }` and labels the result `ReportRunKind.Scheduled`.

## Execution identity

Periodic and asynchronous generation start with a null principal. Applications needing protected
source rows register their own `IMessageContextPropagator` and `IReportGenerateAdvisor`: the
propagator carries an application identity reference in Scheduling's persisted generic message
context, and the advisor resolves and revalidates it before assigning the materialization
principal. See [RunAsync](generation.md#runasync) for the identity boundary.

Configuration-only periodic definitions are armed during startup. Their application propagator must
provide the intended service reference at that scheduling boundary; a request user is not available
there. Persisted definitions armed after a mutation use the state captured by that scheduling call.
Applications that require a background identity should reject absent or revoked references before
publishing a snapshot.

## Definition changes

When the typed scheduler is installed, a successful definition mutation reconciles the schedule
after commit. The effective definition store determines the final job and slot. Ordered selection
uses the operation's captured settings where the committing source supplies the winner and its
committed identity and version still match. A soft-deleted row can retain the valid version of an
earlier operation in the same commit. Physical removal, including ordinary Delete on a definition
without soft delete, makes those earlier settings ineligible and lets the next source supply the winner.
On removal, the default store can supply a fallback to arm immediately. A replacement
`IReportDefinitionStore` supplies the effective definition through `ResolveAsync`, including
changes between the public-name and canonical slots. Report retires displaced slots and
reconciles the selected projection. If the projection identifies a different persisted report,
the removal leaves arming to that report's own mutation or to startup. Applications can override
synchronization for their own store and identity policy.

Report arms only an active periodic winner. A live creation claims the slot in the creator's
execution context when source selection identifies the committed definition as the winner.
A replacement store supplies that evidence by returning the committing definition's UID.
The claim starts a new generation even at the same cadence and fences a
pause of the preceding generation. A projection without a UID can start or update a schedule
but leaves a matching job, pending occurrence, and execution context intact. Cleanup checks
the registered job key (including case) and the recurring, variable-driven Report target.
One-time jobs, anchored recurring jobs, and jobs with typed arguments remain under
host control, as do recurring jobs on hosts that did not enable the Report scheduling bridge.
After an applied write is staged, the mutation prepares a Report callback with that operation's
schedule settings. The callback runs in commit-sink order after persistence succeeds. It reads
the entity's UID and revision at that point and reconciles against the effective definition store
in the mutation scope. Earlier application sinks can override the default synchronization.
Schedule writes check the observed job identity and generation. A superseded callback preserves a generation that still
matches the effective definition and retires an obsolete generation only if it installed it.
If a delayed pause races with reactivation of the same report UID and cadence, Report resumes
from the paused job's current due time and stored execution context. A fire that advanced the
due time before the pause is not replayed. A rollback, a mutation that stages no write, or a
host without the typed scheduler performs no schedule writes.

Register naming advisors for both `SchemataJob` and `SchemataJobExecution`; neither Report
scheduling nor the scheduler supplies a resource-name fallback. See
[Scheduling persistence](../scheduling/persistence.md#resource-naming).

Job writes run in independent transactions after the Report transaction has committed. A write
failure or failure to converge under contention reaches the mutation caller while the committed
Report data remains persisted. The owning unit of work attempts later callbacks and aggregates
multiple failures. Report scheduling provides neither cross-transaction atomicity nor automatic
replay of the Report mutation. For a Report-owned occurrence, generation checks the job revision
and the active periodic definition before running the selected query provider and again after
definition and plan advice, before handing off to the snapshot writer. Built-in eligibility
checks bypass the repository query cache; a stale occurrence rejected at the handoff does not
create a snapshot.

Implementation: `src/Schemata.Report.Foundation/Advisors/AdviceReportScheduleSync.cs`,
`src/Schemata.Report.Foundation/Runtime/ReportSchedule.cs`, and
`src/Schemata.Entity.Repository/ResourceMutation.cs`.

## Retention

Every scheduled run persists a snapshot. A successful write invokes
`ReportRetentionEnforcer<TSnapshot, TChunk>` for the definition's `Retention` policy; see
[Snapshots](snapshots.md) for its count, age, and incomplete-snapshot cleanup rules.

## See also

- [Definitions](definitions.md) — DSL and persisted periodic metadata
- [Snapshots](snapshots.md) — retention and chunk storage
- [Scheduling overview](../scheduling/overview.md) — scheduler jobs and schedule types
- [Scheduled Report cookbook](../../cookbook/scheduled-report.md) — periodic student report recipe
