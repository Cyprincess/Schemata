using System;

namespace Schemata.Push.Foundation;

/// <summary>
///     Raised exclusively when <see cref="PushDestinationPolicy" /> or <see cref="PushHttpHandler" />
///     denies an outbound request before any request body bytes are transmitted.
/// </summary>
public sealed class PushDestinationDeniedException(string reason) : Exception(reason)
{
    /// <summary>Safe, non-sensitive policy denial code (contains no URI, query, token, or secret).</summary>
    public string Reason { get; } = reason;
}
