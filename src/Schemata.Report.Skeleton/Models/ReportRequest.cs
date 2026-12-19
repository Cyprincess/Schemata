#nullable enable
using Schemata.Insight.Skeleton.Queries;
namespace Schemata.Report.Skeleton.Models;

/// <summary>Request to run either a named report definition or an inline insight query.</summary>
public sealed class ReportRequest
{
    /// <summary>Report definition to run, or the report that owns the snapshot of an ad hoc query.</summary>
    public string? Name { get; set; }

    /// <summary>Ad hoc query to run. A persisted query requires an owning report in <see cref="Name" />.</summary>
    public QueryInsightRequest? Query { get; set; }

    /// <summary>Persists the result as a snapshot under the report identified by <see cref="Name" />.</summary>
    public bool Persist { get; set; }
}
