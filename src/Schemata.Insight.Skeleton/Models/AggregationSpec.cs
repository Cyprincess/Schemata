namespace Schemata.Insight.Skeleton.Models;

/// <summary>An aggregation over a field within a group-by.</summary>
public sealed record AggregationSpec
{
    public string              Field    { get; init; } = string.Empty;
    public AggregationFunction Function { get; init; }
    public string              Alias    { get; init; } = string.Empty;
}