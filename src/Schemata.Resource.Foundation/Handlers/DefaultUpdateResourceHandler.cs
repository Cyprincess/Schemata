using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;

using Schemata.Abstractions.Advisors;

namespace Schemata.Resource.Foundation.Handlers;

internal sealed class DefaultUpdateResourceHandler<TEntity, TRequest, TDetail, TSummary>(
    ResourceOperationHandler<TEntity, TRequest, TDetail, TSummary> operation
) : IRequestHandler<UpdateResourceRequest<TEntity, TRequest, TDetail>, UpdateResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    public Task<UpdateResultBase<TDetail>> HandleAsync(
        UpdateResourceRequest<TEntity, TRequest, TDetail> request,
        AdviceContext                                     context,
        CancellationToken                                 ct = default
    ) {
        var execution = context.ServiceProvider.GetService<ResourceDispatchExecutionAccessor>()?.GetFor(request);
        return operation.UpdateAsync(request.Name, request.Request, request.Principal, context, ct, execution);
    }

}
