using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton.Entities;
using Schemata.Abstractions.Advisors;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>Checks whether a complete push subscription address is registered.</summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class ExistsPushSubscriptionHandler<TPushSubscription>(IRepository<TPushSubscription> subscriptions)
    : IRequestHandler<ExistsPushSubscriptionQuery, bool>
    where TPushSubscription : SchemataPushSubscription
{
    public Task<bool> HandleAsync(
        ExistsPushSubscriptionQuery request,
        AdviceContext               context,
        CancellationToken           ct = default
    ) {
        var scope = context.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>();
        return scope.ForOwnerAsync(request.Owner, () => subscriptions.AnyAsync(
            query => query.Where(subscription => subscription.Owner == request.Owner
                                              && subscription.Provider == request.Provider
                                              && subscription.ProviderKey == request.ProviderKey),
            ct).AsTask());
    }
}
