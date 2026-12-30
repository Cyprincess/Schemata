using System;
using System.Collections.Generic;
using Schemata.Push.Skeleton.Control;

namespace Schemata.Push.Skeleton.Models;

/// <summary>Wire request creating a subscription. The owner is derived from the caller.</summary>
public sealed class CreatePushSubscriptionRequest
{
    /// <summary>The transport provider name.</summary>
    public string? Provider { get; set; }

    /// <summary>The transport-specific endpoint identity; input-only and never returned.</summary>
    public string? ProviderKey { get; set; }

    /// <summary>Transport-specific metadata; input-only and never returned.</summary>
    public Dictionary<string, string?>? Metadata { get; set; }

    /// <summary>Input-only material and initial memberships of a managed binding.</summary>
    public PushSubscriptionRegistration? Registration { get; set; }
}

/// <summary>Revokes the stated subscription revision without accepting protocol material.</summary>
public sealed record DeletePushSubscriptionRequest(string? Subscription, Guid BindingVersion, Guid Timestamp);

/// <summary>Conditions a change on the exact subscription and optionally supplies new registration material.</summary>
public sealed record PushSubscriptionChangeInput(
    string? Subscription,
    Guid BindingVersion,
    Guid Timestamp,
    PushSubscriptionRegistration? Registration = null,
    Dictionary<string, string?>? Metadata = null
)
{
    public override string ToString() => nameof(PushSubscriptionChangeInput);
}

/// <summary>Arguments shared by the four membership actions.</summary>
public sealed record PushMembershipInput(string Subscription, Guid BindingVersion, Guid Timestamp, string Value);

/// <summary>A page of subscriptions and the token for the next page, if any.</summary>
public sealed record PushSubscriptionPage<T>(IReadOnlyList<T> Subscriptions, string? NextPageToken);

/// <summary>Wire view of a subscription with provider credentials omitted.</summary>
public sealed class PushSubscriptionInfo
{
    /// <summary>The subscription unique identifier.</summary>
    public Guid Uid { get; set; }

    /// <summary>The full subscription canonical name.</summary>
    public string? CanonicalName { get; set; }

    /// <summary>The transport provider name.</summary>
    public string? Provider { get; set; }

    /// <summary>The current binding version of this subscription.</summary>
    public Guid BindingVersion { get; set; }

    /// <summary>Concurrency token for conditional changes to the subscription.</summary>
    public Guid Timestamp { get; set; }

    /// <summary>Explicit channel memberships.</summary>
    public string[] Channels { get; set; } = [];

    /// <summary>Explicit topic memberships.</summary>
    public string[] Topics { get; set; } = [];

    /// <summary>Whether the owner has paused delivery to this subscription.</summary>
    public bool Paused { get; set; }

    /// <summary>When the subscription was created.</summary>
    public DateTime? CreateTime { get; set; }

    /// <summary>When the subscription was last updated.</summary>
    public DateTime? UpdateTime { get; set; }

    public static PushSubscriptionInfo From(Entities.SchemataPushSubscription subscription) => new() {
        Uid            = subscription.Uid,
        CanonicalName  = subscription.CanonicalName,
        Provider       = subscription.Provider,
        BindingVersion = subscription.BindingVersion,
        Timestamp      = subscription.Timestamp,
        Channels       = subscription.Channels,
        Topics         = subscription.Topics,
        Paused         = subscription.Paused,
        CreateTime     = subscription.CreateTime,
        UpdateTime     = subscription.UpdateTime,
    };
}

/// <summary>Shared wire request DTO bound by HTTP and gRPC control surfaces for sending a notification.</summary>
public sealed class SendPushWireRequest
{
    /// <summary>Single-line notification identifier.</summary>
    public string? Id { get; set; }

    /// <summary>Explicit delivery mode: <c>immediate</c>, <c>queued</c>, or <c>scheduled</c>.</summary>
    public string? Mode { get; set; }

    /// <summary>Scheduled execution time (required for <c>scheduled</c>, forbidden otherwise).</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>Closed versioned content payload.</summary>
    public PushControlContent? Content { get; set; }

    /// <summary>Explicit target (logical audience or fixed endpoints).</summary>
    public PushControlTarget? Target { get; set; }

    /// <summary>Cross-provider delivery options.</summary>
    public PushControlOptions? Options { get; set; }

    /// <summary>Optional business resource canonical name carried onto scheduled operation metadata.</summary>
    public string? Subject { get; set; }

    /// <summary>Application-supplied event origin.</summary>
    public string? Source { get; set; }

    /// <summary>Original occurrence time of the business event.</summary>
    public DateTimeOffset? OccurredAt { get; set; }
}
