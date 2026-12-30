using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Manages <see cref="SchemataPushSubscription" /> addressing rows. A subscription is unique by
///     <c>(owner, provider, providerKey)</c>. The owner is a free-form canonical name, so callers
///     may address users, groups, tags, or any other principal.
/// </summary>
public interface IPushSubscriptionManager
{
    /// <summary>Returns an owner's materialized subscriptions, optionally narrowed to one transport.</summary>
    /// <param name="owner">The owner canonical name.</param>
    /// <param name="provider">An optional transport name filter.</param>
    /// <param name="ct">A cancellation token.</param>
    IAsyncEnumerable<SchemataPushSubscription> GetForOwnerAsync(
        string            owner,
        string?           provider = null,
        CancellationToken ct       = default
    );

    /// <summary>
    ///     Adds or restores a subscription. Identical managed registrations are idempotent;
    ///     a conflicting managed registration requires an explicit conditional change.
    /// </summary>
    /// <param name="owner">The owner canonical name.</param>
    /// <param name="provider">The transport name.</param>
    /// <param name="providerKey">The stable non-sensitive identity for a managed binding.</param>
    /// <param name="metadata">Optional provider-approved non-sensitive metadata.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="registration">The managed binding material and optional initial memberships.</param>
    ValueTask<SchemataPushSubscription?> AddAsync(
        string                       owner,
        string                       provider,
        string                       providerKey,
        Dictionary<string, string?>? metadata = null,
        CancellationToken            ct       = default,
        PushSubscriptionRegistration? registration = null
    );

    /// <summary>Replaces credentials on the exact authorized subscription without changing its endpoint identity.</summary>
    ValueTask<PushSubscriptionInfo> RotateAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, PushBindingMaterial binding,
        CancellationToken ct = default);

    /// <summary>
    ///     Replaces an authorized endpoint, including its protocol metadata and memberships,
    ///     and issues a new binding version. Omitted metadata is cleared.
    /// </summary>
    ValueTask<PushSubscriptionInfo> RebindAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, PushSubscriptionRegistration registration,
        Dictionary<string, string?>? metadata = null, CancellationToken ct = default);

    /// <summary>Conditionally replaces opaque protocol state on the exact authorized subscription.</summary>
    ValueTask<PushSubscriptionInfo> UpdateStateAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, string? state,
        CancellationToken ct = default);

    /// <summary>Adds the authorized binding to an explicit channel.</summary>
    ValueTask<PushSubscriptionInfo> JoinChannelAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string channel,
        CancellationToken ct = default);

    /// <summary>Removes the authorized binding from a channel without changing its topics.</summary>
    ValueTask<PushSubscriptionInfo> LeaveChannelAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string channel,
        CancellationToken ct = default);

    /// <summary>Subscribes the authorized binding to an explicit topic.</summary>
    ValueTask<PushSubscriptionInfo> SubscribeTopicAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string topic,
        CancellationToken ct = default);

    /// <summary>Unsubscribes the authorized binding from a topic without changing its channels.</summary>
    ValueTask<PushSubscriptionInfo> UnsubscribeTopicAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string topic,
        CancellationToken ct = default);

    /// <summary>Pauses delivery without losing memberships or protocol permission.</summary>
    ValueTask<PushSubscriptionInfo> PauseAsync(string owner, string reference, Guid bindingVersion, Guid timestamp,
        CancellationToken ct = default);

    /// <summary>Resumes delivery subject to the binding's current protocol permission.</summary>
    ValueTask<PushSubscriptionInfo> ResumeAsync(string owner, string reference, Guid bindingVersion, Guid timestamp,
        CancellationToken ct = default);

    /// <summary>Revokes the exact subscription revision, if present in the authorized owner scope.</summary>
    ValueTask RemoveAsync(string owner, string reference, Guid bindingVersion, Guid timestamp, CancellationToken ct = default);

    /// <summary>Returns whether a subscription matching <c>(owner, provider, providerKey)</c> exists.</summary>
    /// <param name="owner">The owner canonical name.</param>
    /// <param name="provider">The transport name.</param>
    /// <param name="providerKey">The transport-specific endpoint identity.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<bool> ExistsAsync(string owner, string provider, string providerKey, CancellationToken ct = default);
}
