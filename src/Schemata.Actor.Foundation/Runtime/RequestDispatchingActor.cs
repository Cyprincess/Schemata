using System;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Actor.Skeleton;
using Schemata.Messaging.Skeleton;
using Schemata.Abstractions.Advisors;

namespace Schemata.Actor.Foundation.Runtime;

/// <summary>
///     Built-in stateless <see cref="IActor" /> that serializes calls to a keyed default
///     <see cref="IRequestHandler{TRequest,TResponse}" /> through per-instance mailbox delivery.
///     A bridge module registers it once per route (e.g. <c>Register&lt;RequestDispatchingActor&gt;("flow", FlowConstants.Handlers.Default)</c>)
///     and never needs to author its own <see cref="IActor" />.
/// </summary>
/// <param name="handlerKey">
///     The keyed-service key the handler was registered under, carried in through
///     <see cref="Props.Args" /> at the site that registers this actor type.
/// </param>
public sealed class RequestDispatchingActor(object handlerKey) : IActor
{
    private static readonly ConcurrentDictionary<Type, Type> ResponseTypeCache = new();
    private static readonly ConcurrentDictionary<(Type RequestType, Type ResponseType), Func<IActorContext, object, object, CancellationToken, Task>> DispatchCache = new();

    private static readonly MethodInfo DispatchMethod =
        typeof(RequestDispatchingActor).GetMethod(nameof(DispatchAsync), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException($"Missing {nameof(DispatchAsync)} method on {nameof(RequestDispatchingActor)}.");

    #region IActor Members

    public ValueTask OnStartedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public async ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope) {
        var requestType = envelope.RequestType
                       ?? throw new InvalidOperationException("Request dispatch requires a declared request type in the envelope.");
        if (envelope.Payload is not { } payload || !requestType.IsInstanceOfType(payload)) {
            throw new InvalidOperationException($"The envelope payload is not assignable to '{requestType}'.");
        }

        var responseType = envelope.ResponseType ?? ResponseTypeCache.GetOrAdd(requestType, ResolveResponseType);
        var dispatch     = DispatchCache.GetOrAdd((requestType, responseType), static key => CompileDispatch(key.RequestType, key.ResponseType));

        // An uncaught exception here is left to the shared turn dispatcher: it faults this turn's
        // Ask with the original exception either way, and restarting this stateless actor (its
        // default OnFailedAsync disposition below) is a harmless no-op that keeps the mailbox and
        // pending-reply table intact for whatever is still queued.
        await dispatch(ctx, handlerKey, payload, ctx.Stopping);
    }

    private static Func<IActorContext, object, object, CancellationToken, Task> CompileDispatch(Type requestType, Type responseType) {
        var ctxParam     = Expression.Parameter(typeof(IActorContext), "ctx");
        var keyParam     = Expression.Parameter(typeof(object), "key");
        var payloadParam = Expression.Parameter(typeof(object), "payload");
        var ctParam      = Expression.Parameter(typeof(CancellationToken), "ct");
        var call = Expression.Call(
            DispatchMethod.MakeGenericMethod(requestType, responseType),
            ctxParam,
            keyParam,
            Expression.Convert(payloadParam, requestType),
            ctParam);
        return Expression.Lambda<Func<IActorContext, object, object, CancellationToken, Task>>(
            call, ctxParam, keyParam, payloadParam, ctParam).Compile();
    }

    public ValueTask OnStoppedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    /// <summary>Always restarts: this actor holds no per-instance state, so discarding and rebuilding it is a safe, cheap no-op that keeps the mailbox intact for whatever is still queued.</summary>
    public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception ex) => ValueTask.FromResult(true);

    #endregion

    private static async Task DispatchAsync<TRequest, TResponse>(IActorContext ctx, object key, TRequest request, CancellationToken ct)
        where TRequest : IRequest<TResponse> {
        var handler  = ctx.Services.GetRequiredKeyedService<IRequestHandler<TRequest, TResponse>>(key);
        var response = await handler.HandleAsync(request, new AdviceContext(ctx.Services), ct);
        await ctx.ReplyAsync(response, ct);
    }

    private static Type ResolveResponseType(Type requestType) {
        if (requestType.IsGenericType && requestType.GetGenericTypeDefinition() == typeof(IRequest<>)) {
            return requestType.GetGenericArguments()[0];
        }

        Type? responseType = null;
        foreach (var contract in requestType.GetInterfaces()) {
            if (!contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof(IRequest<>)) {
                continue;
            }
            if (responseType is not null) {
                throw new InvalidOperationException($"'{requestType}' declares multiple request response types. Use Ask or Tell with an explicit IRequest<TResponse> contract.");
            }
            responseType = contract.GetGenericArguments()[0];
        }

        return responseType
            ?? throw new InvalidOperationException($"'{requestType}' does not implement {typeof(IRequest<>)}.");
    }
}
