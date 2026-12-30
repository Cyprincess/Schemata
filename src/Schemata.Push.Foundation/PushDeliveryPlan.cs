using System;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation;

/// <summary>
///     Serializable execution plan persisted in scheduled job arguments, distinguishing initial
///     audience delivery from a single-target retry attempt.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(InitialDelivery), "initial")]
[JsonDerivedType(typeof(RetryDelivery), "retry")]
public abstract record PushDeliveryPlan;

/// <summary>Provider-specific frozen delivery expiry captured at submission time.</summary>
/// <param name="Provider">Case-sensitive provider name.</param>
/// <param name="ExpiresAt">UTC delivery deadline contributed by this provider.</param>
public sealed record ProviderExpiry(string Provider, DateTimeOffset ExpiresAt);

/// <summary>Initial execution plan created at submission with frozen shared and per-provider deadlines.</summary>
public sealed record InitialDelivery(
    PushNotification               Notification,
    PushMode                       Mode,
    DateTimeOffset                 SubmittedAt,
    DateTimeOffset?                ExpiresAt,
    ImmutableArray<ProviderExpiry> Deadlines,
    ImmutableArray<string>         AllowedProviders,
    ImmutableArray<PushEndpoint>   FixedEndpoints
) : PushDeliveryPlan;

/// <summary>Single-target retry plan retaining the original audience, binding, content, and total business attempt ceiling.</summary>
public sealed record RetryDelivery(
    PushDelivery Delivery,
    int          NextAttempt,
    int          MaxAttempts
) : PushDeliveryPlan;
