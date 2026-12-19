#nullable enable

namespace Schemata.Push.Skeleton;

/// <summary>Reported outcome of sending to a single push subscription.</summary>
/// <param name="Subscription">Canonical name of the subscription, when available.</param>
/// <param name="Status">Observed outcome, which does not confirm delivery to the device.</param>
/// <param name="Address">Obfuscated address, when available.</param>
/// <param name="Provider">External message reference, when returned by the provider.</param>
/// <param name="Error">Rejection, expiration, or request failure reason.</param>
/// <param name="StatusCode">External HTTP status code, when a response was received.</param>
public sealed record PushEndpointResult(string? Subscription, TransportStatus Status, string? Address,
    string? Provider, string? Error, int? StatusCode);
