using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Skeleton.Control;

/// <summary>Control-plane command creating or restoring a caller-owned subscription.</summary>
public sealed record CreatePushControlRequest(
    ClaimsPrincipal?             Principal,
    string?                      Provider,
    string?                      ProviderKey,
    Dictionary<string, string?>? Metadata = null,
    PushSubscriptionRegistration? Registration = null
) : ICommand<PushSubscriptionInfo?>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}

/// <summary>Control-plane query listing the caller's subscriptions.</summary>
public sealed record ListPushControlRequest(
    ClaimsPrincipal? Principal,
    string?          Provider = null,
    int              PageSize = 0,
    string?          PageToken = null
) : IQuery<PushSubscriptionPage<PushSubscriptionInfo>>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}

/// <summary>Control-plane command deleting a caller-owned subscription.</summary>
public sealed record DeletePushControlRequest(
    ClaimsPrincipal? Principal,
    string? Subscription,
    Guid BindingVersion,
    Guid Timestamp
) : ICommand, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}

public enum SubscriptionChange
{
    Pause = 1,
    Resume,
    Rotate,
    Rebind,
}

public sealed record ChangePushSubscriptionControlRequest(SubscriptionChange Change, PushSubscriptionChangeInput Input)
    : ICommand<PushSubscriptionInfo>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }

    public override string ToString() => nameof(ChangePushSubscriptionControlRequest);
}

public enum MembershipChange
{
    JoinChannel = 1,
    LeaveChannel,
    SubscribeTopic,
    UnsubscribeTopic,
}

/// <summary>Changes one relationship on an existing binding without enrolling it again.</summary>
public sealed record ChangePushMembershipRequest(
    string           Subscription,
    Guid             BindingVersion,
    Guid             Timestamp,
    MembershipChange Change,
    string           Value
) : ICommand<PushSubscriptionInfo>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

/// <summary>Control-plane command submitting a push notification from HTTP or gRPC.</summary>
public sealed record SendPushControlRequest(
    ClaimsPrincipal?    Principal,
    SendPushWireRequest Request,
    DateTimeOffset      SubmittedAt
) : ICommand<PushResult>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}

/// <summary>Control-plane content payload DTO with Base64/binary bytes.</summary>
public sealed record PushControlContent(
    string? Contract  = null,
    string? MediaType = null,
    byte[]? Bytes     = null
);

/// <summary>Control-plane target DTO with mutually exclusive logical and fixed shapes.</summary>
public sealed record PushControlTarget(
    string?                      Kind       = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null,
    string?                      Channel    = null,
    string?                      Subject    = null,
    string?                      CustomKind = null,
    Dictionary<string, string?>? Params     = null,
    List<SubscriptionRef>?       Endpoints  = null
);

/// <summary>Control-plane cross-provider delivery options DTO.</summary>
public sealed record PushControlOptions(
    PushPriority? Priority    = null,
    TimeSpan?     TimeToLive  = null,
    string?       CollapseKey = null,
    string?       DedupId     = null
);
