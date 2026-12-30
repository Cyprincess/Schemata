#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Event.Tests.Fixtures;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class EventExecutionCancellationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Event_Publication_Uses_The_Execution_Deadline_And_Disposes_Once(bool rabbitMq) {
        using var deadline = new CancellationTokenSource();
        using var caller   = new CancellationTokenSource();
        var state   = new Mock<IAsyncDisposable>();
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
        consume.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _, EventContext _, IReadOnlyList<EventSubscriptionMatch> _, CancellationToken token) => {
                   observedConsume = token;
                   return Task.FromResult(AdviseResult.Continue);
               });
        var handler = new Mock<IEventHandler<Notice>>();
        CancellationToken observedHandler = default;
        handler.Setup(value => value.HandleAsync(It.IsAny<Notice>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns((Notice _, IReadOnlyList<EventSubscriptionMatch> _, AdviceContext _, CancellationToken token) => {
                   observedHandler = token;
                   deadline.Cancel();
                   token.ThrowIfCancellationRequested();
                   return Task.CompletedTask;
               });
        var observer = new Mock<IEventLifecycleObserver>();
        CancellationToken observedObserver = default;
        observer.Setup(value => value.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Returns((EventContext _, EventConsumption _, CancellationToken token) => {
                    observedObserver = token;
                    return Task.CompletedTask;
                });
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.GetName(typeof(Notice))).Returns("notice");
        registry.Setup(value => value.Resolve("notice")).Returns(typeof(Notice));
        registry.Setup(value => value.RequireName(typeof(Notice))).Returns("notice");
        registry.Setup(value => value.GetRouting(typeof(Notice))).Returns(EventRouting.Broadcast);

        var broker = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var registrations = new ServiceCollection()
            .AddScoped(_ => state.Object)
            .AddSingleton(publish.Object)
            .AddSingleton(consume.Object)
            .AddSingleton(handler.Object)
            .AddSingleton(observer.Object)
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new EventDeadlineRunner(provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token));

        if (rabbitMq) {
            registrations.AddScoped<IEventTransport>(_ => new RabbitMqEventTransport(new RabbitMqEventOptions(), broker.Object));
        } else {
            registrations.AddScoped<IEventTransport, InProcessEventTransport>();
        }

        await using var services = registrations.BuildServiceProvider();
        IEventBus       bus      = new EventBus(services);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.PublishAsync(new Notice(), caller.Token));

        Assert.Equal(deadline.Token, error.CancellationToken);
        Assert.Equal(deadline.Token, observedPublish);
        Assert.False(caller.IsCancellationRequested);
        if (!rabbitMq) {
            Assert.Equal(deadline.Token, observedConsume);
            Assert.Equal(deadline.Token, observedHandler);
            Assert.Equal(deadline.Token, observedObserver);
        }

        broker.VerifyNoOtherCalls();
        state.Verify(value => value.DisposeAsync(), Times.Once);
    }

    public sealed record Notice : IEvent;
}
