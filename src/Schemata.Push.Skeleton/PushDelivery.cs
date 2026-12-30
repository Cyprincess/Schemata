using System;
using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>Delivery mode selected for a notification submission.</summary>
public enum PushMode
{
    /// <summary>Deliver synchronously inside the current invocation.</summary>
    Immediate,

    /// <summary>Accept for immediate asynchronous execution through Scheduling when available.</summary>
    Queued,

    /// <summary>Accept for future execution at a specified UTC time through Scheduling when available.</summary>
    Scheduled,
}

/// <summary>Single-target delivery unit retaining immutable content, frozen deadline, and binding version.</summary>
/// <param name="Id">Unique identifier for this single-target delivery.</param>
/// <param name="NotificationId">Parent notification identifier.</param>
/// <param name="Endpoint">The bound endpoint targeted by this delivery.</param>
/// <param name="Content">The immutable content or content reference bound to this delivery.</param>
/// <param name="ExpiresAt">Frozen delivery expiration deadline, or <see langword="null" /> when unbounded.</param>
/// <param name="Options">Cross-provider delivery options.</param>
/// <param name="Subject">Business resource associated with the notification.</param>
/// <param name="Audience">Original selection used to recheck the bound endpoint and obtain its business topic.</param>
/// <param name="Source">Application-supplied event origin.</param>
/// <param name="OccurredAt">Original occurrence time of the business event.</param>
public sealed record PushDelivery(
    string          Id,
    string          NotificationId,
    PushEndpoint    Endpoint,
    PushContent     Content,
    DateTimeOffset? ExpiresAt,
    PushOptions     Options,
    string?         Subject = null,
    PushTarget?     Audience = null,
    string?         Source = null,
    DateTimeOffset? OccurredAt = null
)
{
    /// <summary>Business topic supplied on the original audience, if any.</summary>
    [JsonIgnore]
    public string? Topic => Audience switch {
        RecipientTarget recipient => recipient.Topic,
        ChannelTarget channel     => channel.Topic,
        TopicTarget topic         => topic.Topic,
        FixedTarget fixedTarget   => fixedTarget.Topic,
        _                        => null,
    };

    /// <summary>Time left before the frozen deadline; a nonpositive value means expired.</summary>
    public TimeSpan? RemainingAt(DateTimeOffset now) => ExpiresAt - now;
}

/// <summary>One concrete attempt to deliver a <see cref="PushDelivery" /> through its provider transport.</summary>
/// <param name="Delivery">The delivery unit with content resolved for the current execution.</param>
/// <param name="Number">One-based attempt number within <see cref="PushDelivery.Id" />.</param>
/// <param name="StartedAt">Provisional UTC timestamp recorded when the attempt starts.</param>
public sealed record PushAttempt(
    PushDelivery   Delivery,
    int            Number,
    DateTimeOffset StartedAt
);
