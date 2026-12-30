using Schemata.Abstractions.Resource;
using Schemata.Insight.Skeleton.Catalog;

namespace Schemata.Insight.Skeleton.Plan;

/// <summary>
///     A plan subtree the splitter routes to a single source's driver. It references exactly one
///     source alias, so the driver can lower it without resolving other sources.
/// </summary>
/// <param name="Root">The subtree root.</param>
/// <param name="SourceAlias">The single source alias the subtree references.</param>
/// <param name="Config">The resolved source configuration.</param>
public sealed record SubPlan(PlanNode Root, string SourceAlias, SourceConfig Config)
{
    /// <summary>
    ///     Determines whether the driver enforces source-level access and row-level entitlement for this
    ///     execution.
    /// </summary>
    public bool EnforceSecurity { get; init; } = true;

    /// <summary>Optional paging after all stages of <see cref="Root" /> and row entitlement.</summary>
    public SourcePageRequest? Page { get; init; }
}

/// <summary>A requested window over a fully evaluated source plan.</summary>
/// <param name="Limit">The offset and take over the plan, including one lookahead row in the take.</param>
/// <param name="Mode">The requested total-size mode before applying the window.</param>
public sealed record SourcePageRequest(LimitNode Limit, TotalSizeMode Mode);
