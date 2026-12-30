using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation;

/// <summary>Dispatcher-backed facade for push subscription management.</summary>
public sealed class DefaultPushSubscriptionManager(IRequestDispatcher dispatcher) : IPushSubscriptionManager
{
    public async IAsyncEnumerable<SchemataPushSubscription> GetForOwnerAsync(
        string                                      owner,
        string?                                     provider = null,
        [EnumeratorCancellation] CancellationToken ct       = default
    ) {
        string? token = null;
        do {
            var page = await dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
                new(owner, provider, PageToken: token), ct);
            foreach (var subscription in page.Subscriptions) {
                ct.ThrowIfCancellationRequested();
                yield return subscription;
            }

            token = page.NextPageToken;
        } while (token is not null);
    }

    public async ValueTask<SchemataPushSubscription?> AddAsync(
        string                       owner,
        string                       provider,
        string                       providerKey,
        Dictionary<string, string?>? metadata = null,
        CancellationToken            ct       = default,
        PushSubscriptionRegistration? registration = null
    ) {
        return await dispatcher.SendAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(owner, provider, providerKey, metadata, registration), ct);
    }

    public async ValueTask<PushSubscriptionInfo> RotateAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, PushBindingMaterial binding, CancellationToken ct = default
    ) => await dispatcher.SendAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
        new(owner, reference, bindingVersion, timestamp, new(Binding: binding)), ct);

    public async ValueTask<PushSubscriptionInfo> RebindAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, PushSubscriptionRegistration registration,
        Dictionary<string, string?>? metadata = null, CancellationToken ct = default
    ) => await dispatcher.SendAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
        new(owner, reference, bindingVersion, timestamp, new(Enrollment: new(registration, metadata))), ct);

    public async ValueTask<PushSubscriptionInfo> UpdateStateAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, string? state, CancellationToken ct = default
    ) => await dispatcher.SendAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
        new(owner, reference, bindingVersion, timestamp, new(State: state)), ct);

    public ValueTask<PushSubscriptionInfo> JoinChannelAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string channel, CancellationToken ct = default
    ) => ChangeMembershipAsync(principal, reference, bindingVersion, timestamp, MembershipChange.JoinChannel, channel, ct);

    public ValueTask<PushSubscriptionInfo> LeaveChannelAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string channel, CancellationToken ct = default
    ) => ChangeMembershipAsync(principal, reference, bindingVersion, timestamp, MembershipChange.LeaveChannel, channel, ct);

    public ValueTask<PushSubscriptionInfo> SubscribeTopicAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string topic, CancellationToken ct = default
    ) => ChangeMembershipAsync(principal, reference, bindingVersion, timestamp, MembershipChange.SubscribeTopic, topic, ct);

    public ValueTask<PushSubscriptionInfo> UnsubscribeTopicAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, string topic, CancellationToken ct = default
    ) => ChangeMembershipAsync(principal, reference, bindingVersion, timestamp, MembershipChange.UnsubscribeTopic, topic, ct);

    private async ValueTask<PushSubscriptionInfo> ChangeMembershipAsync(
        ClaimsPrincipal? principal, string reference, Guid bindingVersion, Guid timestamp, MembershipChange change, string value, CancellationToken ct
    ) => await dispatcher.SendAsync<ChangePushMembershipRequest, PushSubscriptionInfo>(
        new(reference, bindingVersion, timestamp, change, value) { Principal = principal }, ct);

    public async ValueTask<PushSubscriptionInfo> PauseAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, CancellationToken ct = default
    ) => await dispatcher.SendAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
        new(owner, reference, bindingVersion, timestamp, new(Paused: true)), ct);

    public async ValueTask<PushSubscriptionInfo> ResumeAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, CancellationToken ct = default
    ) => await dispatcher.SendAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
        new(owner, reference, bindingVersion, timestamp, new(Paused: false)), ct);

    public async ValueTask RemoveAsync(
        string owner, string reference, Guid bindingVersion, Guid timestamp, CancellationToken ct = default
    ) {
        _ = await dispatcher.SendAsync<RemovePushSubscriptionRequest, Unit>(
            new(owner, reference, bindingVersion, timestamp), ct);
    }

    public async ValueTask<bool> ExistsAsync(
        string            owner,
        string            provider,
        string            providerKey,
        CancellationToken ct = default
    ) {
        return await dispatcher.SendAsync<ExistsPushSubscriptionQuery, bool>(
            new(owner, provider, providerKey), ct);
    }
}
