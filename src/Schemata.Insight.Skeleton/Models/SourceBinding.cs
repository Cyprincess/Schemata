namespace Schemata.Insight.Skeleton.Models;

/// <summary>Binds a registered source name to a request-unique alias.</summary>
public sealed record SourceBinding
{
    public string Alias { get; init; } = string.Empty;
    public string Name  { get; init; } = string.Empty;
}