using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Runtime;

/// <summary>Runs a keyed Dispatch handler stage in the mailbox turn.</summary>
/// <param name="handlerKey">The handler registration key supplied in <see cref="Props.Args" />.</param>
public sealed class RequestDispatchingActor(object handlerKey) : IActor
{
    public ValueTask OnStartedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public async ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope) {
        var requestType = envelope.RequestType
                       ?? throw new InvalidOperationException("Request dispatch requires a declared request type in the envelope.");
        ctx.Services.GetRequiredService<ActorTurnIdentity>().BindRequestHandlerKey(handlerKey);
        var response = await RequestTail.InvokeAsync(requestType, envelope.ResponseType, envelope.Payload, handlerKey,
                                                    new AdviceContext(ctx.Services), ctx.Stopping);
        await ctx.ReplyAsync(response, ctx.Stopping);
    }

    public ValueTask OnStoppedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception ex) => ValueTask.FromResult(true);
}
