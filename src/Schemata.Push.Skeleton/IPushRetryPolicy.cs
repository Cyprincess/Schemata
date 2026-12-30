using System;

namespace Schemata.Push.Skeleton;

/// <summary>Retry decision specifying total attempt budget (including attempt 1) and earliest retry time.</summary>
/// <param name="MaxAttempts">Maximum total attempts allowed for this delivery, including the initial attempt.</param>
/// <param name="NotBefore">Earliest UTC timestamp at which the next attempt may run.</param>
public sealed record PushRetry(int MaxAttempts, DateTimeOffset NotBefore);

/// <summary>
///     Optional policy for an attempted, confirmed transient failure during deferred delivery.
///     Push uses a provider-keyed registration when present, or the shared unkeyed registration otherwise.
/// </summary>
public interface IPushRetryPolicy
{
    /// <summary>Returns the retry decision for <paramref name="attempt" />, or <see langword="null" /> to stop retrying.</summary>
    PushRetry? GetRetry(PushAttempt attempt, TransportResult result);
}
