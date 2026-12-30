using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Handlers;

internal sealed class ChangePushMembershipHandler<TSubscription>(
    IPushOwnerResolver owners,
    PushRegistration registration,
    PushSubscriptionScope<TSubscription> scope,
    IResourceMutation<TSubscription> mutation
) : IRequestHandler<ChangePushMembershipRequest, PushSubscriptionInfo>
    where TSubscription : SchemataPushSubscription
{
    public Task<PushSubscriptionInfo> HandleAsync(ChangePushMembershipRequest request, AdviceContext context, CancellationToken ct = default) {
        var owner = owners.Resolve(request.Principal) ?? throw new UnauthenticatedException();
        if (string.IsNullOrWhiteSpace(request.Subscription)
         || ResourceNameDescriptor.ForType<TSubscription>().ParseCanonicalName(request.Subscription) is null) {
            throw PushRegistration.Invalid("subscription");
        }
        if (request.BindingVersion == Guid.Empty) throw PushRegistration.Invalid("binding_version");
        if (request.Timestamp == Guid.Empty) throw PushRegistration.Invalid("timestamp");

        var (channel, join) = request.Change switch {
            MembershipChange.JoinChannel      => (true, true),
            MembershipChange.LeaveChannel     => (true, false),
            MembershipChange.SubscribeTopic   => (false, true),
            MembershipChange.UnsubscribeTopic => (false, false),
            _ => throw PushRegistration.Invalid("change"),
        };
        registration.ValidateMember(request.Value, "value", enforceLength: join);
        return scope.ForOwnerAsync(owner, () => ChangeAsync(request, owner, channel, join, context, ct));
    }

    private async Task<PushSubscriptionInfo> ChangeAsync(
        ChangePushMembershipRequest request, string owner, bool channel, bool join, AdviceContext context, CancellationToken ct
    ) {
        await using var repository = context.ServiceProvider.GetRequiredService<IRepository<TSubscription>>();
        var row = await repository.SingleOrDefaultAsync(
            query => query.Where(candidate => candidate.Owner == owner && candidate.CanonicalName == request.Subscription
                                          && candidate.DeleteTime == null),
            ct, new QueryOptions(IgnoreCache: true));
        if (row is null || !string.Equals(row.Owner, owner, StringComparison.Ordinal)
         || !string.Equals(row.CanonicalName, request.Subscription, StringComparison.Ordinal)) throw new NotFoundException();

        if (join) {
            await registration.AuthorizeMembershipAsync(request.Principal, owner, row.Provider ?? string.Empty,
                channel ? [request.Value] : [], channel ? [] : [request.Value], ct);
        }
        if (row.BindingVersion != request.BindingVersion) throw new AbortedException();

        var members = channel ? row.Channels : row.Topics;
        var index = Array.IndexOf(members, request.Value);
        if (join == (index >= 0)) return PushSubscriptionInfo.From(row);
        if (row.Timestamp != request.Timestamp) throw new AbortedException();

        string[] changed = join
            ? [..members, request.Value]
            : [..members.AsSpan(0, index), ..members.AsSpan(index + 1)];
        registration.ValidateCollection(changed, channel ? "channels" : "topics");

        await using var transaction = repository.Begin();
        if (channel) row.Channels = changed;
        else row.Topics = changed;
        if (await mutation.UpdateAsync(row, transaction, ct: ct) != MutationResult.Applied) throw new FailedPreconditionException();
        await transaction.CommitAsync(ct);
        return PushSubscriptionInfo.From(row);
    }
}
