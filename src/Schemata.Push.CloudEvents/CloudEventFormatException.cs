using System;

namespace Schemata.Push.CloudEvents;

/// <summary>Safe redacted validation or encoding failure carrying only a machine-readable reason code.</summary>
public sealed class CloudEventFormatException(string reason) : InvalidOperationException(reason)
{
    /// <summary>Safe machine-readable reason code (never includes payloads, addresses, or credentials).</summary>
    public string Reason { get; } = reason;
}
