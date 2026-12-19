using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Security.Skeleton;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

public sealed class ResourceEntitlementUpdateAdvisor<TEntity, TRequest, TDetail>(IEntitlementProvider<TEntity, TRequest> entitlement)
    : IResourceUpdateRequestAdvisor<TEntity, TRequest, TDetail>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public int Order => ResourceSecurityAdvisorOrders.Entitlement;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                              ctx,
        TRequest                                   request,
        ResourceRequestContainer<TEntity>          container,
        ClaimsPrincipal?                           principal,
        HandledResponse<UpdateResultBase<TDetail>> handled,
        CancellationToken                          ct = default
    ) {
        await ResourceAccessStage.ApplyEntitlementAsync(entitlement, container, nameof(Operations.Update), request, principal, ct);
        return AdviseResult.Continue;
    }
}