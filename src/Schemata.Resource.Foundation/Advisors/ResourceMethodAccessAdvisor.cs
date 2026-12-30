using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Security.Skeleton;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

public sealed class ResourceMethodAccessAdvisor<TEntity, TRequest, TResponse>(IAccessProvider<TEntity, TRequest> access, IPermissionResolver permissions)
    : IResourceMethodAdvisor<TEntity, TRequest, TResponse>
    where TEntity : class, ICanonicalName
    where TRequest : class
    where TResponse : class, ICanonicalName
{
    public int Order => ResourceSecurityAdvisorOrders.Access;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                                         ctx,
        ResourceMethodExecution<TEntity, TRequest, TResponse> execution,
        CancellationToken                                     ct = default
    ) {
        var entity = execution.Entity ?? throw new InvalidOperationException("Instance authorization requires a loaded resource.");
        await ResourceAccessStage.EnsureInstanceAsync(access, permissions, entity,
            execution.Verb, execution.Request, execution.Principal, ct);
        return AdviseResult.Continue;
    }
}
