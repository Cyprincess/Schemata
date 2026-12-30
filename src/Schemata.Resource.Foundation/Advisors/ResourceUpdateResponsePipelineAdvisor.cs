using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Shapes the Update response detail on the wrap pipeline, after the handler persists and maps the
///     resource.
/// </summary>
/// <typeparam name="TEntity">The entity type being updated.</typeparam>
/// <typeparam name="TRequest">The request DTO type carrying update data.</typeparam>
/// <typeparam name="TDetail">The resource detail response type.</typeparam>
public sealed class ResourceUpdateResponsePipelineAdvisor<TEntity, TRequest, TDetail>
    : IRequestPipelineAdvisor<UpdateResourceRequest<TEntity, TRequest, TDetail>, UpdateResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    #region IRequestPipelineAdvisor<UpdateResourceRequest<TEntity,TRequest,TDetail>,UpdateResultBase<TDetail>> Members

    public int Order => ResourceDetailResponsePipelineAdvisor.DefaultOrder;

    public async Task<UpdateResultBase<TDetail>> AdviseAsync(
        AdviceContext                                         ctx,
        UpdateResourceRequest<TEntity, TRequest, TDetail>     request,
        RequestHandlerContinuation<UpdateResultBase<TDetail>> next,
        CancellationToken                                     ct
    ) {
        var response = await next(ct);
        ResourceDetailResponsePipelineAdvisor.ShapeParent(response.Detail, typeof(TEntity));
        if (request.Request is not IValidation { ValidateOnly: true }
         && response is not ResourceDetailResponsePipelineAdvisor.AuthoritativeUpdateResult<TDetail>) {
            ResourceDetailResponsePipelineAdvisor.FillTag<TEntity, TDetail>(ctx, response.Detail);
        }

        return response;
    }

    #endregion
}
