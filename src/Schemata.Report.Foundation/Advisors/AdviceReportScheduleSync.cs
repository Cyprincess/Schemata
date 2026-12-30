#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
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
///     immutable schedule projection at staging time. The callback uses the definition store registered in
///     the mutation scope.
/// </summary>
/// <typeparam name="TReport">The report entity type.</typeparam>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class AdviceReportScheduleSync<TReport, TJob, TExecution>(IServiceProvider services)
    : IResourceMutationCommittedAdvisor<TReport>
    where TReport : SchemataReport
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public int Order => Orders.Extension;

    public Func<CancellationToken, Task>? Prepare(TReport entity, Operations operation) {
        ArgumentNullException.ThrowIfNull(entity);

        var scheduler = services.GetService<IScheduler<TJob, TExecution>>();
        if (scheduler is null) return null;

        if (entity.Name is not { } name || string.IsNullOrWhiteSpace(name)) return null;
        var projection = ReportScheduleProjection.Capture(entity);
        var physical = operation is Operations.Expunge or Operations.Purge
                    || (operation is Operations.Delete && entity is not ISoftDelete);
        var removed = physical || operation is Operations.Delete || projection.Deleted;
        var created = operation is Operations.Create && !removed;
        return ct => ReconcileAsync(scheduler, name, projection, entity.Uid, entity.Timestamp, created, removed, physical, ct);
    }

    private Task ReconcileAsync(
        IScheduler<TJob, TExecution> scheduler,
        string                       name,
        ReportScheduleProjection     projection,
        Guid                         uid,
        Guid                         timestamp,
        bool                         created,
        bool                         removed,
        bool                         physical,
        CancellationToken            ct
    ) {
        var definitions = services.GetRequiredService<IReportDefinitionStore>();
        var parent = new AdviceContext(services);
        var jobKey = ReportJobKeyResolver.ResolveEffectiveKey(services);
        var slots = new HashSet<string>(StringComparer.Ordinal) {
            projection.SlotKey, ReportJobKeyResolver.Slot(null, name),
        };
        var select = definitions.BindMutation<TReport>(projection, name, uid, timestamp, created, removed, physical, ct);
        return ReportSchedule<TJob, TExecution>.ReconcileAsync(scheduler, select, slots, jobKey, parent, ct, uid);
    }
}
