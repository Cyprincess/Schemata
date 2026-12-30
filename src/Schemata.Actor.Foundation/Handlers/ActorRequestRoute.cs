using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Handlers;

/// <summary>Places a keyed handler stage in the actor turn selected for its request.</summary>
public sealed class ActorRequestRoute<TRequest, TResult>(string defaultHandlerKey)
    : IRequestRoute<TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    public async Task<TResult> InvokeAsync(TRequest request, AdviceContext context, AdviceContext? parent, CancellationToken ct,
        RequestHandlerBoundary<TRequest, TResult>? atHandler = null, ResourceDispatchExecution? execution = null) {
        var caller = context.ServiceProvider;
        var routing = caller.GetRequiredService<IActorRouting<TRequest>>();
        if (await routing.ResolveAsync(request, caller, ct) is not { } id) {
            return await RequestTail.InvokeAsync(request, defaultHandlerKey, context, ct, atHandler, execution);
        }

        var actors = caller.GetRequiredService<IActorSystem>();
        if (parent is not null && actors is IActorTurnLookup lookup && lookup.IsCurrent(id, caller)) {
            return await InvokeInTurnAsync(request, context, ct, atHandler, execution);
        }

        var actor = await actors.GetAsync(id);
        if (parent is not null && actor is IActorTurnTarget target && await target.IsCurrentAsync(caller)) {
            return await InvokeInTurnAsync(request, context, ct, atHandler, execution);
        }

        var messageContext = MessageContexts.Capture(caller);
        if (atHandler is null && execution is null) {
            return await actor.AskAsync<TRequest, TResult>(caller, request, messageContext, ct: ct);
        }

        var continuation = new RequestContinuation<TRequest, TResult>(request, atHandler, execution);
        try {
            return await actor.AskAsync<RequestContinuation<TRequest, TResult>, TResult>(caller, continuation, messageContext, ct: ct);
        } finally {
            continuation.Abandon();
        }
    }

    private static Task<TResult> InvokeInTurnAsync(TRequest request, AdviceContext context, CancellationToken ct,
        RequestHandlerBoundary<TRequest, TResult>? atHandler, ResourceDispatchExecution? execution) {
        var key = context.ServiceProvider.GetRequiredService<ActorTurnIdentity>().RequestHandlerKey
               ?? throw new InvalidOperationException("The current actor turn has no request handler key.");
        return RequestTail.InvokeAsync(request, key, context, ct, atHandler, execution);
    }
}
