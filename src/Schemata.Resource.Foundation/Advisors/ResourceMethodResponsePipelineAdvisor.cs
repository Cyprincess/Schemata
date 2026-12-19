using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Shapes the AIP-136 custom-method response on the verb envelope's wrap pipeline: derives
///     <see cref="IChild.Parent" /> from the response's own canonical name, then sets the
///     <see cref="IFreshness.EntityTag" /> through <see cref="IEntityTagProvider" />.
/// </summary>
/// <typeparam name="TEntity">The resource entity type behind the method.</typeparam>
/// <typeparam name="TRequest">The custom method's request DTO type.</typeparam>
/// <typeparam name="TResponse">The custom method's response type.</typeparam>
public sealed class ResourceMethodResponsePipelineAdvisor<TEntity, TRequest, TResponse>
    : IRequestPipelineAdvisor<ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse>
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<TResponse>
    where TResponse : class, ICanonicalName
{
    #region IRequestPipelineAdvisor<ResourceMethodRequest<TEntity,TRequest,TResponse>,TResponse> Members

    public int Order => ResourceDetailResponsePipelineAdvisor.DefaultOrder;

    public async Task<TResponse> AdviseAsync(
        AdviceContext                                       ctx,
        ResourceMethodRequest<TEntity, TRequest, TResponse> request,
        RequestHandlerContinuation<TResponse>               next,
        CancellationToken                                   ct
    ) {
        var response = await next(ct);
        if (response is IChild) {
            var entity = response.CanonicalName is { Length: > 0 } canonical
                ? ctx.ServiceProvider.GetService<IResourceTypeResolver>()?.Resolve(canonical)
                : null;
            ResourceDetailResponsePipelineAdvisor.ShapeParent(response, entity ?? typeof(TEntity));
        }

        ResourceDetailResponsePipelineAdvisor.ShapeTag<TEntity, TResponse>(ctx, response, response as IFreshness);
        return response;
    }

    #endregion
}