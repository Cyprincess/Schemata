#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Event.Skeleton.Entities;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Event.Foundation.Tests;

[Trait("Layer", "Integration")]
public sealed class EventExecutionCancellationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Event_Publication_Uses_The_Execution_Deadline_And_Disposes_Once(bool rabbitMq) {
        using var deadline = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var state = new Mock<IAsyncDisposable>();
        var publish = new Mock<IEventPublishAdvisor>();
        CancellationToken observedPublish = default;
        publish.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext context, EventContext _, CancellationToken token) => {
                   context.ServiceProvider.GetRequiredService<IAsyncDisposable>();
                   observedPublish = token;
                   if (rabbitMq) deadline.Cancel();
                   token.ThrowIfCancellationRequested();
                   return Task.FromResult(AdviseResult.Continue);
               });
        var consume = new Mock<IEventConsumeAdvisor>();
        CancellationToken observedConsume = default;
        consume.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _, EventContext _, CancellationToken token) => {
                   observedConsume = token;
                   return Task.FromResult(AdviseResult.Continue);
               });
        var handler = new Mock<IEventHandler<Notice>>();
        CancellationToken observedHandler = default;
        handler.Setup(value => value.HandleAsync(It.IsAny<Notice>(), It.IsAny<CancellationToken>()))
               .Returns((Notice _, CancellationToken token) => {
                   observedHandler = token;
                   deadline.Cancel();
                   token.ThrowIfCancellationRequested();
                   return Task.CompletedTask;
               });
        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(value => value.ListAsync(
            It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(EmptyAsync());
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.RequireName(typeof(Notice))).Returns("notice");
        registry.Setup(value => value.GetRouting(typeof(Notice))).Returns(EventRouting.Broadcast);
        await using var services = new ServiceCollection()
            .AddScoped(_ => state.Object)
            .AddSingleton(publish.Object).AddSingleton(consume.Object).AddSingleton(handler.Object)
            .AddSingleton(subscriptions.Object).AddSingleton(registry.Object)
            .AddScoped<IEventDispatchContext, EventDispatchContext>()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new DeadlineRunner(provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token))
            .BuildServiceProvider();
        var json = Options.Create(new JsonSerializerOptions());
        var broker = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        IEventBus bus = rabbitMq ? new RabbitMqEventBus(Options.Create(new RabbitMqEventOptions()),
            broker.Object, registry.Object, services, json) : new InProcessEventBus(services, json);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.PublishAsync(new Notice(), caller.Token));

        Assert.Equal(deadline.Token, error.CancellationToken);
        Assert.Equal(deadline.Token, observedPublish);
        Assert.False(caller.IsCancellationRequested);
        if (!rabbitMq) {
            Assert.Equal(deadline.Token, observedConsume);
            Assert.Equal(deadline.Token, observedHandler);
        }
        broker.VerifyNoOtherCalls();
        state.Verify(value => value.DisposeAsync(), Times.Once);
    }

    private static async IAsyncEnumerable<SchemataEventSubscription> EmptyAsync() { yield break; }

    public sealed record Notice : IEvent;

    internal sealed class DeadlineRunner(IMessageExecutionScopeFactory scopes, CancellationToken deadline) : IMessageExecutionScopeRunner
    {
        public ValueTask<T> RunAsync<T>(MessageContext? context,
            Func<IServiceProvider, CancellationToken, ValueTask<T>> work, CancellationToken ct = default) =>
            new MessageExecutionScopeRunner(scopes).RunAsync(context, work, deadline);
    }
}
