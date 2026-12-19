using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Closes <see cref="ResourceIdempotencyPipelineAdvisor{TEntity,TRequest,TEnvelope,TDetail,TResponse}" />
///     for AIP-136 custom-method dispatches: the verb is the operation token, the key target is the
///     addressed instance name or collection parent, and replays and commits are the identity pair over the method's own
///     response. The framework envelope carries the execution, and a normal business dispatcher
///     return supplies the completion evidence.
/// </summary>
/// <typeparam name="TEntity">The resource entity type behind the method.</typeparam>
/// <typeparam name="TRequest">The custom method's request DTO type.</typeparam>
/// <typeparam name="TResponse">The custom method's response type.</typeparam>
public sealed class ResourceMethodIdempotencyPipelineAdvisor<TEntity, TRequest, TResponse>
    : ResourceIdempotencyPipelineAdvisor<TEntity, TRequest, ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse, TResponse>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName, IRequest<TResponse>, IRequestPrincipal
    where TResponse : class, ICanonicalName
{
    public ResourceMethodIdempotencyPipelineAdvisor()
        : base(static envelope => envelope.Verb,
            static envelope => envelope.Request,
            static envelope => envelope.Parent ?? string.Empty,
            static response => response,
            static response => response) { }

    protected override string GetTargetName(AdviceContext ctx, ResourceMethodRequest<TEntity, TRequest, TResponse> request) {
        if (ResourceMethodBinding.Resolve<TEntity, TRequest, TResponse>(ctx.ServiceProvider, request.Verb).Scope == ResourceMethodScope.Instance) {
            return request.Name ?? string.Empty;
        }

        ResourceMethodBinding.SetParent<TEntity>(request.Request, request.Parent);
        return base.GetTargetName(ctx, request);
    }

    protected override Task AuthorizeReplayAsync(AdviceContext ctx,
        ResourceMethodRequest<TEntity, TRequest, TResponse> request, TResponse detail, CancellationToken ct) {
        if (ResourceMethodBinding.Resolve<TEntity, TRequest, TResponse>(ctx.ServiceProvider, request.Verb).Scope != ResourceMethodScope.Instance
         || ctx.ServiceProvider.GetKeyedService<ResourceAccessStage>(typeof(TEntity)) is null) {
            return Task.CompletedTask;
        }

        request.Request.CanonicalName = request.Name;
        return ResourceAccessStage.EnsureReplayAsync<TEntity, TRequest>(ctx.ServiceProvider, request.Verb,
            request.Name, request.Request, request.Principal, ct);
    }
}
