using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Derives the Get response parent from the returned resource name.
/// </summary>
/// <typeparam name="TEntity">The entity type being read.</typeparam>
/// <typeparam name="TDetail">The resource detail response type.</typeparam>
public sealed class ResourceGetResponsePipelineAdvisor<TEntity, TDetail>
    : IRequestPipelineAdvisor<GetResourceQueryRequest<TEntity, TDetail>, GetResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    #region IRequestPipelineAdvisor<GetResourceQueryRequest<TEntity,TDetail>,GetResultBase<TDetail>> Members

    public int Order => ResourceDetailResponsePipelineAdvisor.DefaultOrder;

    public async Task<GetResultBase<TDetail>> AdviseAsync(
        AdviceContext                                      ctx,
        GetResourceQueryRequest<TEntity, TDetail>          request,
        RequestHandlerContinuation<GetResultBase<TDetail>> next,
        CancellationToken                                  ct
    ) {
        var response = await next(ct);
        ResourceDetailResponsePipelineAdvisor.ShapeParent(response.Detail, typeof(TEntity));
        if (response is not ResourceDetailResponsePipelineAdvisor.AuthoritativeGetResult<TDetail>) {
            ResourceDetailResponsePipelineAdvisor.FillTag<TEntity, TDetail>(ctx, response.Detail);
        }

        return response;
    }

    #endregion
}