namespace Schemata.Insight.Skeleton.Models;

/// <summary>Joins two source aliases using a predicate evaluated over both sides.</summary>
public sealed record JoinSpec
{
    public string             Left  { get; init; } = string.Empty;
    public string             Right { get; init; } = string.Empty;
    public JoinKind           Kind  { get; init; }
    public InsightExpression? On    { get; init; }
}