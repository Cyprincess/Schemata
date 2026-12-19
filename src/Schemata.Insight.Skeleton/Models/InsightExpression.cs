namespace Schemata.Insight.Skeleton.Models;

/// <summary>The unified type for every expression slot: source text plus an optional language override.</summary>
public sealed record InsightExpression
{
    public string Source { get; init; } = string.Empty;

    /// <summary>When omitted, the request or module supplies the language.</summary>
    public string? Language { get; init; }
}