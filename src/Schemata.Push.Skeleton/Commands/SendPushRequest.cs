using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Dispatch;

namespace Schemata.Push.Skeleton.Commands;

/// <summary>Submits a notification for immediate, queued, or scheduled delivery.</summary>
/// <param name="Notification">The common notification passed to every selected provider.</param>
/// <param name="Mode">The requested execution mode.</param>
/// <param name="SubmittedAt">The time stamped at the trusted entry point.</param>
/// <param name="At">The requested execution time for scheduled delivery.</param>
public sealed record SendPushRequest(
    PushNotification Notification,
    PushMode         Mode,
    DateTimeOffset   SubmittedAt,
    DateTimeOffset?  At
) : ICommand<PushResult>
{
    /// <summary>Caller supplied by the control handler after transport authentication.</summary>
    [JsonIgnore]
    public ClaimsPrincipal? ControlPrincipal { get; init; }
}
