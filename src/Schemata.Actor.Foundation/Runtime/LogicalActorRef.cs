using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Runtime;

internal sealed class LogicalActorRef<TActor>(InProcessActorSystem<TActor> system, ActorId id, Props props, MessageContext captured) : IActorRef, IActorTurnTarget
    where TActor : SchemataActor, new()
{
    public ActorId Id { get; } = id;

    public ValueTask<bool> IsCurrentAsync(IServiceProvider invocation) =>
        ValueTask.FromResult(system.IsCurrentTurn(Id, invocation));

    public async ValueTask TellAsync<T>(IServiceProvider services, T message, MessageContext? context = null, CancellationToken ct = default)
        where T : IMessage {
        var activation = await system.ResolveForSendAsync(services, Id, props, ct, context ?? captured);
        await activation.TellAsync(services, message, context ?? captured, ct);
    }

    public async ValueTask<bool> TellReminderAsync(
        IServiceProvider  services,
        IMessage          message,
        MessageContext    messageContext,
        ActorReminderFire fire,
        CancellationToken ct = default
    ) {
        var activation = await system.ResolveForSendAsync(services, Id, props, ct, messageContext);
        return await activation.TellReminderAsync(services, message, messageContext, fire, ct);
    }

    public async ValueTask<TResponse> AskAsync<TRequest, TResponse>(IServiceProvider services, TRequest request, MessageContext? context = null,
        TimeSpan? timeout = null, CancellationToken ct = default) where TRequest : IRequest<TResponse> {
        system.RejectSelfAsk(services, Id);
        if (timeout is null) {
            var activation = await system.ResolveForSendAsync(services, Id, props, ct, context ?? captured);
            return await activation.AskAsync<TRequest, TResponse>(services, request, context ?? captured, null, ct);
        }
        using var deadline = new CancellationTokenSource(timeout.Value);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try {
            var activation = await system.ResolveForSendAsync(services, Id, props, linked.Token, context ?? captured);
            return await activation.AskAsync<TRequest, TResponse>(services, request, context ?? captured, null, linked.Token);
        } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) {
            throw new TimeoutException($"Actor '{Id}' did not reply before the timeout.");
        }
    }
}
