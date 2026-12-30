using System.Text.Json;

namespace Schemata.Dispatch;

/// <summary>Safe wire projection of a remote request execution failure.</summary>
/// <param name="Kind">Agreed failure category (<c>domain</c>, <c>cancelled</c>, <c>internal</c>, or <c>unknown</c>).</param>
/// <param name="Code">HTTP-aligned status code associated with the failure.</param>
/// <param name="Status">Optional protocol status label (for example <c>INTERNAL</c> or <c>INVALID_ARGUMENT</c>).</param>
/// <param name="Details">Safe allowlisted structured details JSON element.</param>
public sealed record RequestFailure(
    string      Kind,
    int         Code,
    string?     Status,
    JsonElement Details
);

/// <summary>Agreed <see cref="RequestFailure.Kind" /> labels shared by remote dispatchers and failure codecs.</summary>
public static class RequestFailureKinds
{
    public const string Domain    = "domain";
    public const string Cancelled = "cancelled";
    public const string Internal  = "internal";
    public const string Unknown   = "unknown";
}
