using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Security.Skeleton;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

public sealed class ResourceGetAccessAdvisor<TEntity, TDetail>(IAccessProvider<TEntity, GetRequest> access, IPermissionResolver permissions)
    : IResourceGetAdvisor<TEntity, TDetail>
    where TEntity : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public int Order => ResourceSecurityAdvisorOrders.Access;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                           ctx,
        GetRequest                              request,
        TEntity                                 entity,
        ClaimsPrincipal?                        principal,
        HandledResponse<GetResultBase<TDetail>> handled,
        CancellationToken                       ct = default
    ) {
        if (!AnonymousAccess.IsAnonymous<TEntity>(nameof(Operations.Get))) {
            await AuthorizeHelper.EnsureAsync(access, permissions, entity,
                                              new() { Operation = nameof(Operations.Get), Request = request, Stage = AccessStage.Instance, Name = entity.CanonicalName },
                                              entity.CanonicalName ?? string.Empty, principal, ct);
        }

        return AdviseResult.Continue;
    }
}