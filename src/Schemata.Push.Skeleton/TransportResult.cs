using System;

namespace Schemata.Push.Skeleton;

/// <summary>Outcome reported for one bound destination by an <see cref="IPushTransport" />.</summary>
/// <param name="Status">The observed transport status.</param>
/// <param name="Reason">Optional safe, non-sensitive diagnostic code.</param>
/// <param name="Receipt">Optional filtered, non-sensitive provider receipt identifier.</param>
/// <param name="RetryAt">Optional earliest UTC timestamp advised by the provider or protocol before retrying.</param>
public record TransportResult(
    TransportStatus Status,
    string?         Reason  = null,
    string?         Receipt = null,
    DateTimeOffset? RetryAt = null
);

/// <summary>
///     Marker subtype returned by an <see cref="IPushTransport" /> only when it can prove no
///     outbound request was transmitted (such as filter mismatch, policy denial, revocation,
///     expiry, or preflight rate limiting).
/// </summary>
public sealed record PushNotSent : TransportResult
{
    public PushNotSent(TransportStatus status, string reason, DateTimeOffset? retryAt = null)
        : base(status, reason, RetryAt: retryAt) {
        if (status is not (TransportStatus.Skipped
                        or TransportStatus.Rejected
                        or TransportStatus.Revoked
                        or TransportStatus.Expired
                        or TransportStatus.TransientFailure)) {
            throw new ArgumentOutOfRangeException(nameof(status));
        }
    }
}
