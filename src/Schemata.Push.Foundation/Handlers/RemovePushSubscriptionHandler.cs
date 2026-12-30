using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton.Entities;
using Schemata.Abstractions.Advisors;
using Schemata.Common;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>Revokes a subscription only if its owner, binding version and revision still match.</summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class RemovePushSubscriptionHandler<TPushSubscription>(
    IRepository<TPushSubscription>       subscriptions,
    IResourceMutation<TPushSubscription> mutation)
    : IRequestHandler<RemovePushSubscriptionRequest, Unit>
    where TPushSubscription : SchemataPushSubscription
{
    public Task<Unit> HandleAsync(
        RemovePushSubscriptionRequest request,
        AdviceContext                 context,
        CancellationToken             ct = default
    ) {
        if (ResourceNameDescriptor.ForType<TPushSubscription>().ParseCanonicalName(request.Reference) is null) {
            throw PushRegistration.Invalid("subscription");
        }
        if (request.BindingVersion == Guid.Empty) throw PushRegistration.Invalid("binding_version");
        if (request.Timestamp == Guid.Empty) throw PushRegistration.Invalid("timestamp");

        var scope = context.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>();
        return scope.ForOwnerAsync(request.Owner, () => RemoveAsync(request, ct));
    }

    private async Task<Unit> RemoveAsync(RemovePushSubscriptionRequest request, CancellationToken ct) {
        var subscription = await subscriptions.FirstOrDefaultAsync(
            query => query.Where(candidate => candidate.Owner == request.Owner
                                          && candidate.CanonicalName == request.Reference),
            ct,
            new QueryOptions(IgnoreCache: true));
        if (subscription is null || !string.Equals(subscription.Owner, request.Owner, StringComparison.Ordinal)
         || !string.Equals(subscription.CanonicalName, request.Reference, StringComparison.Ordinal)) return Unit.Value;
        if (subscription.BindingVersion != request.BindingVersion || subscription.Timestamp != request.Timestamp) throw new AbortedException();

        if (await mutation.DeleteAsync(subscription, null, ct: ct) != MutationResult.Applied) {
            throw new FailedPreconditionException();
        }

        return Unit.Value;
    }
}
