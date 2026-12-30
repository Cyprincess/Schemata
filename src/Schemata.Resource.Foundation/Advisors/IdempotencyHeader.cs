namespace Schemata.Resource.Foundation.Advisors;

/// <summary>Identifies a cached entry and its request fingerprint without deserializing a replay payload.</summary>
internal sealed class IdempotencyHeader
{
    public string? Kind { get; set; }
    public string? Hash { get; set; }
    public string? PayloadHash { get; set; }
}