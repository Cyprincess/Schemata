namespace Schemata.Push.Skeleton;

/// <summary>Observed per-endpoint delivery status reported by a push transport or preflight check.</summary>
public enum TransportStatus
{
    /// <summary>The upstream provider accepted the request (does not imply end-user consumption).</summary>
    Accepted,

    /// <summary>The request was rejected permanently or failed preflight validation/policy.</summary>
    Rejected,

    /// <summary>The delivery experienced a confirmed non-accepted transient failure or preflight rate limit.</summary>
    TransientFailure,

    /// <summary>The delivery lifetime elapsed or the upstream provider reported the target expired/gone.</summary>
    Expired,

    /// <summary>The bound endpoint version was revoked, deleted, or rotated before transmission.</summary>
    Revoked,

    /// <summary>The provider intentionally skipped this target without transmitting.</summary>
    Skipped,

    /// <summary>Transmission progress or upstream acceptance could not be determined.</summary>
    Unknown,
}
