#nullable enable

using System;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Report.Foundation.Jobs;

namespace Schemata.Report.Foundation;

/// <summary>The entity triple selected for Report registration.</summary>
public sealed class ReportRegistration(Type report, Type snapshot, Type chunk)
{
    internal const string SelectionKey = "Schemata.Report.Selection";

    /// <summary>Persisted report-definition entity type.</summary>
    public Type Report { get; } = report;

    /// <summary>Persisted snapshot-header entity type.</summary>
    public Type Snapshot { get; } = snapshot;

    /// <summary>Persisted snapshot-chunk entity type.</summary>
    public Type Chunk { get; } = chunk;

    internal Type JobType { get; } = typeof(ReportGenerationJob<,,>).MakeGenericType(report, snapshot, chunk);

    internal IResourceBuilder? Builder { get; set; }

    internal static ReportRegistration Select(SchemataOptions schemata, Type report, Type snapshot, Type chunk) {
        if (schemata.Get<ReportRegistration>(SelectionKey) is { } selected) {
            selected.EnsureMatches(report, snapshot, chunk);
            return selected;
        }

        var registration = new ReportRegistration(report, snapshot, chunk);
        schemata.Set(SelectionKey, registration);
        return registration;
    }

    internal void EnsureMatches(Type report, Type snapshot, Type chunk) {
        if (Report != report || Snapshot != snapshot || Chunk != chunk) {
            throw new InvalidOperationException(
                $"Report already selected ({Report.FullName}, {Snapshot.FullName}, {Chunk.FullName}); "
              + $"({report.FullName}, {snapshot.FullName}, {chunk.FullName}) conflicts with that selection.");
        }
    }
}
