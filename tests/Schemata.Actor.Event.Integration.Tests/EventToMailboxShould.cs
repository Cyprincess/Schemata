using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Actor.Event.Integration.Tests.Fixtures;
using Schemata.Actor.Foundation;
using Schemata.Actor.Skeleton;
using Schemata.Core;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Actor.Event.Integration.Tests;

/// <summary>
///     Exercises the event-to-mailbox bridge through the real <see cref="IEventBus" /> pipeline
///     without any event or subscription repositories.
/// </summary>
public class EventToMailboxShould
{
    [Fact]
    public async Task PublishAsync_RegisteredRoute_DeliversEventInstanceToResolvedActorMailboxThroughTheRealBus() {
        var inbox    = new RecordingInbox();
        var services = new ServiceCollection();
        services.AddSingleton(inbox);
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess());
        builder.UseActor(actor => {
            actor.Register<RecordingActor>("recorder");
            actor.UseEvent()
                 .RouteEvent<OrderPlaced, OrderPlacedRoute>()
                 // Repeated identical route installation must deduplicate without double delivery.
                 .RouteEvent<OrderPlaced, OrderPlacedRoute>()
                 // Distinct explicit routes each receive one delivery; null-returning routes are skipped.
                 .RouteEvent<OrderPlaced, AuditOrderPlacedRoute>()
                 .RouteEvent<OrderPlaced, NullOrderPlacedRoute>();
        });
        builder.Invoke(services);

        await using var root = services.BuildServiceProvider();
        await using var caller = root.CreateAsyncScope();

        var @event = new OrderPlaced("order-1");
        await using (var scope = root.CreateAsyncScope()) {
            var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();
            await bus.PublishAsync(@event);
        }

        var primaryId = new ActorId("recorder", "order-1");
        var auditId   = new ActorId("recorder", "audit:order-1");

        var receivedPrimary = Assert.IsType<OrderPlaced>(await inbox.WaitAsync(primaryId).WaitAsync(TimeSpan.FromSeconds(5)));
        var receivedAudit   = Assert.IsType<OrderPlaced>(await inbox.WaitAsync(auditId).WaitAsync(TimeSpan.FromSeconds(5)));

        // Synchronize mailbox drain via AskAsync before asserting exact single-delivery counts.
        var system = caller.ServiceProvider.GetRequiredService<IActorSystem>();
        Assert.Equal(@event, await (await system.GetAsync(primaryId)).AskAsync<GetReceived, Schemata.Dispatch.IMessage?>(caller.ServiceProvider, new()));
        Assert.Equal(@event, await (await system.GetAsync(auditId)).AskAsync<GetReceived, Schemata.Dispatch.IMessage?>(caller.ServiceProvider, new()));

        Assert.Equal("order-1", receivedPrimary.OrderId);
        Assert.Equal("order-1", receivedAudit.OrderId);
        Assert.Single(inbox.MessagesFor(primaryId));
        Assert.Single(inbox.MessagesFor(auditId));
        await Task.WhenAll(system.StopAsync(primaryId), system.StopAsync(auditId));
    }

    [Fact]
    public async Task PublishAsync_Forwards_Once_When_Application_Handlers_Are_Also_Registered() {
        var inbox = new RecordingInbox();
        var typed = new List<OrderPlaced>();
        var all = new List<IEvent>();
        var services = new ServiceCollection();
        services.AddSingleton(inbox);
        services.AddSingleton<IEventHandler<OrderPlaced>>(new Observer<OrderPlaced>(typed));
        services.AddSingleton<IEventHandler<IEvent>>(new Observer<IEvent>(all));

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess());
        builder.UseActor(actor => {
            actor.Register<RecordingActor>("recorder");
            actor.UseEvent().RouteEvent<OrderPlaced, OrderPlacedRoute>();
        });
        builder.Invoke(services);

        await using var root = services.BuildServiceProvider();
        await using var caller = root.CreateAsyncScope();

        var @event = new OrderPlaced("order-7");
        await caller.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(@event);

        Assert.Equal(@event, Assert.Single(typed));
        Assert.Equal(@event, Assert.Single(all));

        var targetId = new ActorId("recorder", "order-7");
        var received = Assert.IsType<OrderPlaced>(await inbox.WaitAsync(targetId).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("order-7", received.OrderId);
        await caller.ServiceProvider.GetRequiredService<IActorSystem>().StopAsync(targetId);
        Assert.Single(inbox.MessagesFor(targetId));
    }

    [Fact]
    public async Task PublishAsync_Does_Not_Forward_An_Event_With_No_Actor_Route() {
        var services = new ServiceCollection();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess());
        builder.UseActor(actor => {
            actor.Register<RecordingActor>("recorder");
            actor.UseEvent().RouteEvent<OrderPlaced, OrderPlacedRoute>();
        });
        builder.Invoke(services);

        await using var root = services.BuildServiceProvider();
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        var system = invocation.GetRequiredService<IActorSystem>();
        var bus = invocation.GetRequiredService<IEventBus>();
        var target = await system.GetAsync(new("recorder", "one"));
        var delivered = new OrderPlaced("one");
        await bus.PublishAsync(delivered);
        Assert.Equal(delivered, await target.AskAsync<GetReceived, Schemata.Dispatch.IMessage?>(invocation, new()));

        await bus.PublishAsync(new OrderCancelled("one"));
        Assert.Equal(delivered, await target.AskAsync<GetReceived, Schemata.Dispatch.IMessage?>(invocation, new()));
        await system.StopAsync(target.Id);
    }

    private sealed class AuditOrderPlacedRoute : IEventActorRoute<OrderPlaced>
    {
        public ActorId? Resolve(OrderPlaced @event) => new("recorder", $"audit:{@event.OrderId}");
    }

    private sealed class NullOrderPlacedRoute : IEventActorRoute<OrderPlaced>
    {
        public ActorId? Resolve(OrderPlaced @event) => null;
    }

    private sealed class Observer<TEvent>(List<TEvent> received) : IEventHandler<TEvent> where TEvent : IEvent
    {
        public Task HandleAsync(TEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            received.Add(@event);
            return Task.CompletedTask;
        }
    }
}
