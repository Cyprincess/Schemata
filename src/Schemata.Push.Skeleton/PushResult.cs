using System;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Resource;

namespace Schemata.Push.Skeleton;

/// <summary>Mutually exclusive result of a push submission: either executed immediately or accepted for scheduling.</summary>
/// <param name="NotificationId">The submitted notification identifier.</param>
/// <param name="Requested">The delivery mode requested by the caller.</param>
/// <param name="Actual">The delivery mode actually executed.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PushExecuted), "executed")]
[JsonDerivedType(typeof(PushAccepted), "accepted")]
public abstract record PushResult(string NotificationId, PushMode Requested, PushMode Actual);

/// <summary>Push result returned when delivery executed immediately (either requested or via missing-scheduler fallback).</summary>
/// <param name="NotificationId">The submitted notification identifier.</param>
/// <param name="Requested">The delivery mode requested by the caller.</param>
/// <param name="Report">Per-target delivery report produced by the execution.</param>
/// <param name="FallbackReason">Non-null safe reason code when a queued or scheduled request ran immediately because no scheduler was installed.</param>
public sealed record PushExecuted(
    string     NotificationId,
    PushMode   Requested,
    PushReport Report,
    string?    FallbackReason = null
) : PushResult(NotificationId, Requested, PushMode.Immediate);

/// <summary>Push result returned when Scheduling durably accepted the request for deferred execution.</summary>
/// <param name="NotificationId">The submitted notification identifier.</param>
/// <param name="Requested">The queued or scheduled mode requested by the caller.</param>
/// <param name="Operation">The durable scheduling operation tracking execution.</param>
public sealed record PushAccepted(
    string    NotificationId,
    PushMode  Requested,
    Operation Operation
) : PushResult(NotificationId, Requested, Requested);

/// <summary>Aggregate classification of a <see cref="PushReport" /> across its resolved endpoints.</summary>
public enum PushSummary
{
    /// <summary>No endpoints matched the target.</summary>
    Unmatched,

    /// <summary>Every resolved endpoint was accepted by its upstream provider.</summary>
    AllAccepted,

    /// <summary>At least one endpoint was accepted and at least one failed definitively, with no unknown outcomes.</summary>
    PartialFailure,

    /// <summary>No endpoint was accepted and no endpoint had an unknown outcome.</summary>
    AllFailed,

    /// <summary>At least one endpoint experienced an unknown delivery outcome.</summary>
    Unknown,
}

/// <summary>Per-endpoint delivery report produced by one execution of a push plan.</summary>
/// <param name="NotificationId">The submitted notification identifier.</param>
/// <param name="Summary">Aggregate classification across <paramref name="Outcomes" />.</param>
/// <param name="Outcomes">Observed per-endpoint outcomes in fixed execution order.</param>
public sealed record PushReport(
    string                          NotificationId,
    PushSummary                     Summary,
    ImmutableArray<DeliveryOutcome> Outcomes
);

/// <summary>Observed delivery outcome for one bound endpoint.</summary>
/// <param name="DeliveryId">Unique single-target delivery identifier.</param>
/// <param name="Endpoint">The bound endpoint targeted.</param>
/// <param name="Attempt">One-based business attempt for this delivery, independent of Scheduling claims. <see langword="null" /> means no send was attempted.</param>
/// <param name="StartedAt">UTC attempt start time when attempted, or <see langword="null" /> when nothing was sent.</param>
/// <param name="Result">The transport outcome for this target.</param>
/// <param name="Retry">Optional accepted scheduling operation for the next per-target retry attempt.</param>
/// <param name="RetryReason">Optional safe reason explaining why a retry was not scheduled.</param>
public sealed record DeliveryOutcome(
    string          DeliveryId,
    PushEndpoint    Endpoint,
    int?            Attempt,
    DateTimeOffset? StartedAt,
    TransportResult Result,
    Operation?      Retry       = null,
    string?         RetryReason = null
);
