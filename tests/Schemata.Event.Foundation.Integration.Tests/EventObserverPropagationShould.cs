using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

public class EventObserverPropagationShould
{
    private const string EventName = "sample-event";

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Empty_Aggregate_From_Consume_Observer_Is_Not_Swallowed() {
        var failure = new AggregateException();
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        await using var root = BuildLocal(s => s.AddSingleton(observer.Object));
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        Assert.Same(failure, await Assert.ThrowsAsync<AggregateException>(() => bus.PublishAsync(new SampleEvent())));
    }

    [Fact]
    public async Task Consumed_Observer_Failure_Propagates_After_Later_Observer_Sees_Failed() {
        var failure = new InvalidOperationException("consume observer failed");
        var failing = new Mock<IEventLifecycleObserver>();
        failing.SetupGet(o => o.Order).Returns(0);
        failing.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        failing.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(failure);

        EventConsumption? seenByLater = null;
        var later = new Mock<IEventLifecycleObserver>();
        later.SetupGet(o => o.Order).Returns(100);
        later.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        later.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
             .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => seenByLater = result)
             .Returns(Task.CompletedTask);

        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);

        await using var root = BuildLocal(s => s
            .AddSingleton(failing.Object)
            .AddSingleton(later.Object)
            .AddSingleton(handler.Object));

        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Same(failure, ex);
        Assert.NotNull(seenByLater);
        Assert.Equal(EventConsumptionStatus.Failed, seenByLater.Status);
        Assert.Same(failure, seenByLater.Error);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Published_Observer_Failure_Propagates_Before_Handler_Dispatch() {
        var failure  = new InvalidOperationException("publish observer failed");
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        var handler = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);

        await using var root = BuildLocal(s => s
            .AddSingleton(observer.Object)
            .AddSingleton(handler.Object));

        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent())));
        handler.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task SourceBearing_Publish_Preserves_The_Source_For_Observers(bool correlated) {
        var stamp  = Guid.NewGuid();
        var source = new SampleSource("orders/o1", stamp);
        EventContext? published = null;
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, CancellationToken>((context, _) => published = context)
                .Returns(Task.CompletedTask);
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

        await using var root  = BuildLocal(s => s.AddSingleton(observer.Object));
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        if (correlated) {
            await bus.PublishAsync(new SampleEvent(), source, new Dictionary<string, string> { ["order"] = "o1" });
        } else {
            await bus.PublishAsync(new SampleEvent(), source);
        }

        Assert.NotNull(published);
        Assert.NotNull(published.Source);
        Assert.Equal("orders/o1", published.Source.CanonicalName);
        Assert.Equal(stamp, published.Source.Timestamp);
        if (correlated) {
            Assert.Equal("o1", published.Correlation["order"]);
            Assert.False(published.Correlation.ContainsKey("ORDER"));
        } else {
            Assert.Empty(published.Correlation);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task RabbitMq_Published_Observer_Failure_Propagates_Before_Opening_Connection() {
        var failure  = new InvalidOperationException("publish observer failed");
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.GetName(typeof(SampleEvent))).Returns(EventName);
        registry.Setup(value => value.RequireName(typeof(SampleEvent))).Returns(EventName);
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        await using var services = new ServiceCollection()
            .AddSingleton(observer.Object)
            .AddSingleton(registry.Object)
            .AddScoped<IEventTransport>(_ => new RabbitMqEventTransport(new RabbitMqEventOptions(), connections.Object))
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();
        var bus = new EventBus(services);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent())));
        connections.VerifyNoOtherCalls();
    }

    private static ServiceProvider BuildLocal(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<SampleEvent>(EventName)
               .UseProducer(p => p.UseInProcess());
        builder.Invoke(services);
        configure(services);
        return services.BuildServiceProvider();
    }

    public sealed class SampleEvent : IEvent;

    private sealed class SampleSource(string canonicalName, Guid timestamp) : ICanonicalName, IConcurrency
    {
        public string? Name          { get; set; } = canonicalName;
        public string? CanonicalName { get; set; } = canonicalName;
        public Guid    Timestamp     { get; set; } = timestamp;
    }
}
