using System;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>Outcome classification attached to <see cref="EventPublishException" />.</summary>
public enum EventPublishStatus
{
    /// <summary>The broker returned a mandatory message as unroutable.</summary>
    Unroutable,

    /// <summary>The broker negatively acknowledged (rejected) the published message.</summary>
    BrokerRejected,

    /// <summary>The send failed or was interrupted after submission with an indeterminate broker outcome.</summary>
    Unknown,

    /// <summary>The broker confirmed the publish, but subsequent cleanup, observation, or scope disposal failed.</summary>
    Confirmed,
}

/// <summary>
///     Reports a classified broker publication outcome alongside the generated <see cref="EventId" />
///     and the underlying failure.
/// </summary>
public sealed class EventPublishException(EventPublishStatus status, string eventId, Exception inner)
    : Exception($"Event '{eventId}' publish ended with status '{status}'.", inner)
{
    /// <summary>The classified publication status.</summary>
    public EventPublishStatus Status { get; } = status;

    /// <summary>The event identity generated for this publication.</summary>
    public string EventId { get; } = eventId;
}
