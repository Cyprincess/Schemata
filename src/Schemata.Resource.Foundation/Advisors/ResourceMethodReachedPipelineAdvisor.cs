using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Tracks the active <see cref="ResourceDispatchExecution" /> keyed by inner request instance
///     within the current DI scope so <see cref="ResourceMethodReachedPipelineAdvisor{TRequest,TResponse}" />
///     can record handler reachability immediately after inner pipeline validation and security checks pass.
/// </summary>
internal sealed class ResourceMethodDispatchAccessor
{
    private readonly Dictionary<object, ResourceDispatchExecution?> _active = new(ReferenceEqualityComparer.Instance);

    public void Enter(object request, ResourceDispatchExecution? dispatch) {
        _active[request] = dispatch;
    }

    public void Exit(object request) {
        _active.Remove(request);
    }

    public bool TryGet(object request, out ResourceDispatchExecution? dispatch) {
        return _active.TryGetValue(request, out dispatch);
    }
}

/// <summary>
///     Marks <see cref="ResourceDispatchExecution.MarkReached" /> immediately before the inner
///     custom-method handler executes, after all lower-order validation and pipeline advisors pass.
/// </summary>
internal sealed class ResourceMethodReachedPipelineAdvisor<TRequest, TResponse>
    : IRequestPipelineAdvisor<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public int Order => int.MaxValue;

    public Task<TResponse> AdviseAsync(
        AdviceContext                         ctx,
        TRequest                              request,
        RequestHandlerContinuation<TResponse> next,
        CancellationToken                     ct
    ) {
        if (ctx.ServiceProvider.GetService<ResourceMethodDispatchAccessor>() is { } accessor
         && accessor.TryGet(request, out var dispatch)) {
            dispatch?.MarkReached();
        }

        return next(ct);
    }
}
