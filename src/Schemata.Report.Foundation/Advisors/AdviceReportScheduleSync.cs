#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using static Schemata.Abstractions.SchemataConstants;
using Operations = Schemata.Abstractions.Entities.Operations;

namespace Schemata.Report.Foundation.Advisors;

/// <summary>
///     Synchronizes report schedules after a committed report mutation. <see cref="Prepare" /> captures an
///     immutable per-operation projection at staging time; the returned callback runs only after the owning
///     unit of work commits and respects definition-store precedence.
/// </summary>
/// <typeparam name="TReport">The report entity type.</typeparam>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class AdviceReportScheduleSync<TReport, TJob, TExecution>(
    IScheduler<TJob, TExecution> scheduler,
    IRepository<TJob>            jobs,
    IReportDefinitionStore       definitions
) : IResourceMutationCommittedAdvisor<TReport>
    where TReport : SchemataReport
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public int Order => Orders.Extension;

    public Func<CancellationToken, Task>? Prepare(TReport entity, Operations operation) {
        ArgumentNullException.ThrowIfNull(entity);

        var projection = ReportScheduleProjection.Capture(entity);
        if (projection.Name is not { } name || string.IsNullOrWhiteSpace(name)) return null;

        return operation switch {
            Operations.Create or Operations.Undelete when projection.ActivePeriodic
                => ct => ReconcileAsync(name, projection, operation, ct),
            Operations.Update or Operations.Delete or Operations.Expunge or Operations.Purge
                => ct => ReconcileAsync(name, projection, operation, ct),
            _ => null,
        };
    }

    private async Task ReconcileAsync(
        string name, ReportScheduleProjection projection, Operations operation, CancellationToken ct
    ) {
        // Keep the committed callback's projection for the database source, even when a later
        // mutation in the same unit of work changed or removed the row.
        var selected = definitions is CompositeReportDefinitionStore composite
            ? await composite.ResolveBeforeDatabaseAsync<TReport>(name, ct)
            : (await definitions.ResolveAsync(name, ct))?.Report;
        var selectedSlot = selected is null ? null : ReportJobKeyResolver.Slot(selected);
        if (selected is not null && (definitions is CompositeReportDefinitionStore || selectedSlot != projection.SlotKey)) {
            if (selectedSlot != projection.SlotKey) {
                await ReportSchedule<TJob, TExecution>.DisarmAsync(scheduler, jobs, projection, ct);
            }

            return;
        }

        if (operation is Operations.Update or Operations.Delete or Operations.Expunge or Operations.Purge) {
            await ReportSchedule<TJob, TExecution>.DisarmAsync(scheduler, jobs, projection, ct);
        }

        if (projection.ActivePeriodic && operation is (Operations.Create or Operations.Undelete or Operations.Update)) {
            await ReportSchedule<TJob, TExecution>.ArmAsync(scheduler, projection, ct);
        }
    }
}
