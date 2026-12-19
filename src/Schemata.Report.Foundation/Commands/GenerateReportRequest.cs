#nullable enable
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Resource;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Messaging.Skeleton;

namespace Schemata.Report.Foundation.Commands;

public sealed class GenerateReportRequest : ICommand<Operation>, IRequestPrincipal, IReportScoped
{
    /// <summary>Report definition to generate, or the report that owns the snapshot of an ad hoc query.</summary>
    public string? Name { get; set; }

    /// <summary>Ad hoc query to generate. A persisted query requires an owning report in <see cref="Name" />.</summary>
    public QueryInsightRequest? Query { get; set; }

    /// <summary>Persists the result as a snapshot under the report identified by <see cref="Name" />.</summary>
    public bool Persist { get; set; }

    /// <summary>Whether generation runs inline and returns a terminal operation.</summary>
    public bool Sync { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }

    [JsonIgnore]
    public string? ReportKey => Name;
}
