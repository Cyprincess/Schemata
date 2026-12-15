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
using Schemata.Advice;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Event.Skeleton.Entities;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Xunit;

namespace Schemata.Event.Foundation.Tests;

public class InProcessEventBusShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Publish_Propagates_Lifecycle_Observer_Failure() {
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.RequireName(typeof(SampleEvent))).Returns("sample");
        registry.Setup(r => r.GetRouting(It.IsAny<Type>())).Returns(EventRouting.Broadcast);

        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(r => r.ListAsync(
                          It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                     .Returns(EmptyAsync<SchemataEventSubscription>());

        var throwing = new Mock<IEventLifecycleObserver>();
        throwing.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("observer boom"));
        var trailing = new Mock<IEventLifecycleObserver>();

        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton(subscriptions.Object)
                                  .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
                                  .AddSingleton<HandlerResolver>()
                                  .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>().AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                  .AddSingleton<IEventHandler<SampleEvent>>(Mock.Of<IEventHandler<SampleEvent>>())
                                  .AddSingleton(throwing.Object)
                                  .AddSingleton(trailing.Object)
                                  .BuildServiceProvider();

        var bus = new InProcessEventBus(services, Options.Create(new JsonSerializerOptions()));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal("observer boom", failure.Message);
        trailing.Verify(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Consume_Advisor_Block_Skips_Handler_And_Throws() {
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.RequireName(typeof(SampleEvent))).Returns("sample");
        registry.Setup(r => r.GetRouting(It.IsAny<Type>())).Returns(EventRouting.Broadcast);

        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(r => r.ListAsync(
                          It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                     .Returns(EmptyAsync<SchemataEventSubscription>());

        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Block);

        var handler  = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton(subscriptions.Object)
                                  .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
                                  .AddSingleton<HandlerResolver>()
                                  .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
                                  .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                  .AddSingleton(advisor.Object)
                                  .AddSingleton(handler.Object)
                                  .AddSingleton(observer.Object)
                                  .BuildServiceProvider();

        var bus = new InProcessEventBus(services, Options.Create(new JsonSerializerOptions()));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal("Event consume blocked by advisor.", ex.Message);
        handler.VerifyNoOtherCalls();
        observer.Verify(o => o.OnConsumedAsync(It.Is<EventContext>(ctx => ctx.Exception == ex), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Consume_Advisor_Handle_Skips_Handler_And_Completes() {
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.RequireName(typeof(SampleEvent))).Returns("sample");
        registry.Setup(r => r.GetRouting(It.IsAny<Type>())).Returns(EventRouting.Broadcast);

        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(r => r.ListAsync(
                          It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                     .Returns(EmptyAsync<SchemataEventSubscription>());

        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Handle);

        var handler  = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton(subscriptions.Object)
                                  .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
                                  .AddSingleton<HandlerResolver>()
                                  .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
                                  .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                  .AddSingleton(advisor.Object)
                                  .AddSingleton(handler.Object)
                                  .AddSingleton(observer.Object)
                                  .BuildServiceProvider();

        var bus = new InProcessEventBus(services, Options.Create(new JsonSerializerOptions()));

        await bus.PublishAsync(new SampleEvent());

        handler.VerifyNoOtherCalls();
        observer.Verify(o => o.OnConsumedAsync(It.Is<EventContext>(ctx => ctx.Exception == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Handler_And_Observer_Failures_Aggregate_Without_Dropping_Exceptions() {
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.RequireName(typeof(SampleEvent))).Returns("sample");
        registry.Setup(r => r.GetRouting(It.IsAny<Type>())).Returns(EventRouting.Broadcast);

        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(r => r.ListAsync(
                          It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                     .Returns(EmptyAsync<SchemataEventSubscription>());

        var handlerFailure   = new InvalidOperationException("handler boom");
        var observerFailure1 = new ApplicationException("observer 1 boom");
        var observerFailure2 = new TimeoutException("observer 2 boom");

        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(handlerFailure);

        var observer1 = new Mock<IEventLifecycleObserver>();
        observer1.SetupGet(o => o.Order).Returns(1);
        observer1.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer1.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).ThrowsAsync(observerFailure1);

        var observer2 = new Mock<IEventLifecycleObserver>();
        observer2.SetupGet(o => o.Order).Returns(2);
        observer2.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer2.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).ThrowsAsync(observerFailure2);

        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton(subscriptions.Object)
                                  .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
                                  .AddSingleton<HandlerResolver>()
                                  .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
                                  .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                  .AddSingleton(handler.Object)
                                  .AddSingleton(observer1.Object)
                                  .AddSingleton(observer2.Object)
                                  .BuildServiceProvider();

        var bus = new InProcessEventBus(services, Options.Create(new JsonSerializerOptions()));

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal([handlerFailure, observerFailure1, observerFailure2], aggregate.InnerExceptions);
    }

    private static async IAsyncEnumerable<T> EmptyAsync<T>() {
        yield break;
    }

    public sealed class SampleEvent : IEvent;
}
