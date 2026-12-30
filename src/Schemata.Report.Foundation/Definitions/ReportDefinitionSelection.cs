using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Common;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Definitions;

internal interface IReportScheduleDefinitions
{
    ValueTask<SelectedReport?> FindAsync(string name, CancellationToken ct);

    Func<ValueTask<ReportScheduleSelection>> BindMutation<TReport>(
        ReportScheduleProjection change, string name, Guid uid, Guid timestamp,
        bool created, bool removed, bool physicallyRemoved, CancellationToken ct
    ) where TReport : SchemataReport;
}

internal static class ReportDefinitionSelection
{
    internal static async ValueTask<SelectedReport?> FindScheduledAsync(
        this IReportDefinitionStore store, string target, CancellationToken ct, string? subject = null
    ) {
        var schedule = store as IReportScheduleDefinitions;
        if (string.Equals(target, subject, StringComparison.Ordinal)
         && ResourceNameDescriptor.ForType<SchemataReport>().ParseCanonicalName(target) is { LeafName: var leaf }) {
            return await FindAsync(leaf);
        }

        var selected = await FindAsync(target);
        return selected?.Report.Name is { } name && !string.Equals(name, target, StringComparison.Ordinal)
            ? await FindAsync(name)
            : selected;

        ValueTask<SelectedReport?> FindAsync(string name) => schedule is { } definitions
            ? definitions.FindAsync(name, ct)
            : ResolveAsync(store, name, ct);
    }

    internal static Func<ValueTask<ReportScheduleSelection>> BindMutation<TReport>(
        this IReportDefinitionStore store, ReportScheduleProjection change, string name, Guid uid, Guid timestamp,
        bool created, bool removed, bool physicallyRemoved, CancellationToken ct
    ) where TReport : SchemataReport {
        return store is IReportScheduleDefinitions definitions
            ? definitions.BindMutation<TReport>(change, name, uid, timestamp, created, removed, physicallyRemoved, ct)
            : SelectAsync;

        async ValueTask<ReportScheduleSelection> SelectAsync() {
            if (await store.FindScheduledAsync(name, ct) is not { Report: var report }) return new(null);

            var sameOwner = report.Uid != Guid.Empty && report.Uid == uid;
            var superseded = sameOwner && report.Timestamp != Guid.Empty && report.Timestamp != timestamp;
            var arm = removed && report.Uid != Guid.Empty && !sameOwner ? ReportScheduleArm.None
                : created && sameOwner ? ReportScheduleArm.Claim
                : ReportScheduleArm.IfChanged;
            return new(ReportScheduleProjection.Capture(report), report.Uid, superseded, arm);
        }
    }

    private static async ValueTask<SelectedReport?> ResolveAsync(
        IReportDefinitionStore store, string name, CancellationToken ct
    ) => await store.ResolveAsync(name, ct) is { } match ? new(null, match.Report, match.Query) : null;
}
