#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Definitions;

/// <summary>Composes report-definition sources in registration order.</summary>
/// <remarks>
///     Every <see cref="IReportDefinitionSource" /> is a singleton that scopes internally, so the composite
///     resolves them once at construction. Periodic scheduling follows the same precedence: a definition
///     shadowed for reads by a higher-precedence source is never scheduled.
/// </remarks>
public sealed class CompositeReportDefinitionStore(
    IServiceProvider services
) : IReportDefinitionStore, IReportScheduleDefinitions
{
    private readonly IReportDefinitionSource[] _sources = [.. services.GetServices<IReportDefinitionSource>()];

    public ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(
        string            name,
        CancellationToken ct = default
    ) => SelectAsync<(SchemataReport Report, QueryInsightRequest Query)>(
        name, 0, _sources.Length, default, static (source, name, _, ct) => source.ResolveAsync(name, ct), ct);

    Func<ValueTask<ReportScheduleSelection>> IReportScheduleDefinitions.BindMutation<TReport>(
        ReportScheduleProjection change, string name, Guid uid, Guid timestamp,
        bool created, bool removed, bool physicallyRemoved, CancellationToken ct
    ) {
        var source = services.GetRequiredService<IReportMutationSource<TReport>>();
        var index = Array.FindIndex(_sources, candidate => ReferenceEquals(candidate, source));
        return () => SelectMutationAsync(source, index, change, name, uid, timestamp, created, removed, physicallyRemoved, ct);
    }

    private async ValueTask<ReportScheduleSelection> SelectMutationAsync<TReport>(
        IReportMutationSource<TReport> source, int index, ReportScheduleProjection change, string name, Guid uid, Guid timestamp,
        bool created, bool removed, bool physicallyRemoved, CancellationToken ct
    ) where TReport : SchemataReport {
        var fresh = new QueryOptions(IgnoreCache: true);
        if (await FindAsync(name, 0, index < 0 ? _sources.Length : index, fresh, ct) is { } higher) {
            return new(ReportScheduleProjection.Capture(higher.Report), higher.Report.Uid);
        }

        if (index < 0) return new(null);

        var current = await _sources[index].FindAsync(name, fresh, ct);
        // A live owner takes precedence over an older tombstone. The same commit's tombstone
        // still permits the earlier staged projections from that commit.
        var matching = current ?? (physicallyRemoved ? null : await source.FindByUidAsync(uid, ct));
        var superseded = matching is null ? !physicallyRemoved : matching.Uid != uid || matching.Timestamp != timestamp;
        if (superseded && current is not null) return new(ReportScheduleProjection.Capture(current), current.Uid, Superseded: true);
        if (!superseded && !removed) {
            return new(change, uid, Arm: created && current is not null ? ReportScheduleArm.Claim : ReportScheduleArm.IfChanged);
        }

        return await FindAsync(name, index + 1, _sources.Length, fresh, ct) is { } fallback
            ? new(ReportScheduleProjection.Capture(fallback.Report), fallback.Report.Uid, superseded)
            : new(null, Superseded: superseded);
    }

    ValueTask<SelectedReport?> IReportScheduleDefinitions.FindAsync(string name, CancellationToken ct) =>
        FindAsync(name, 0, _sources.Length, new(IgnoreCache: true), ct);

    public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync(
        [EnumeratorCancellation] CancellationToken ct = default
    ) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < _sources.Length; index++) {
            await foreach (var report in _sources[index].ListPeriodicAsync(ct)) {
                var name = report.Name ?? report.CanonicalName;
                if (name is null || !seen.Add(name)) {
                    continue;
                }

                if (await FindAsync(name, 0, index, default, ct) is not null) {
                    continue;
                }

                yield return report;
            }
        }
    }

    private ValueTask<SelectedReport?> FindAsync(string name, int start, int end, QueryOptions options, CancellationToken ct) =>
        SelectAsync<SelectedReport>(name, start, end, options, static async (source, name, options, ct) =>
            await source.FindAsync(name, options, ct) is { } report ? new(source, report) : null, ct);

    private async ValueTask<TResult?> SelectAsync<TResult>(
        string name, int start, int end, QueryOptions options,
        Func<IReportDefinitionSource, string, QueryOptions, CancellationToken, ValueTask<TResult?>> resolve,
        CancellationToken ct
    ) where TResult : struct {
        for (var index = start; index < end; index++) {
            if (await resolve(_sources[index], name, options, ct) is { } selected) return selected;
        }

        return null;
    }
}

internal readonly record struct ReportScheduleSelection(
    ReportScheduleProjection? Effective, Guid OwnerUid = default, bool Superseded = false,
    ReportScheduleArm Arm = ReportScheduleArm.IfChanged);

internal enum ReportScheduleArm
{
    IfChanged,
    Claim,
    None,
}
