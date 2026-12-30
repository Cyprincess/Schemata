using System.Collections.Immutable;

namespace Schemata.Insight.Skeleton.Models;

/// <summary>Groups by keys and aggregates.</summary>
public sealed record GroupByTransform
{
    public ImmutableArray<string>          Keys         { get; init; } = [];
    public ImmutableArray<AggregationSpec> Aggregations { get; init; } = [];
}