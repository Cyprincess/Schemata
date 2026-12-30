using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Event.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class RabbitMqEventTransportShould
{
    private const string EventName = "orders/placed";

    [Fact]
    public async Task Confirmed_Publish_Survives_Observer_Failure_Without_Resend() {
        var publishGate      = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveredCalls   = 0;
        var observerFailure  = new InvalidOperationException("post-confirm observer failed");

        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(() => {
                    deliveredCalls++;
                    return Task.FromException(observerFailure);
                });
        var localHandler = new Mock<IEventHandler<OrderEvent>>(MockBehavior.Strict);

        var channel = CreatePublishChannelMock();
        channel.Setup(c => c.BasicPublishAsync(
                   "schemata.events",
                   EventName,
                   true,
                   It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(),
                   It.IsAny<CancellationToken>()))
               .Returns(() => {
                   publishSubmitted.TrySetResult();
                   return new ValueTask(publishGate.Task);
               });

        var connections = CreateConnectionProvider(channel);
        await using var root = BuildProducerHost(connections.Object, s => s
            .AddSingleton(observer.Object)
            .AddSingleton(localHandler.Object));

        await using var scope = root.CreateAsyncScope();
        var bus         = scope.ServiceProvider.GetRequiredService<IEventBus>();
        var publishTask = bus.PublishAsync(new OrderEvent("o-1"));

        await publishSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, deliveredCalls);
        Assert.False(publishTask.IsCompleted);

        publishGate.SetResult();

        var ex = await Assert.ThrowsAsync<EventPublishException>(() => publishTask);
        Assert.Equal(EventPublishStatus.Confirmed, ex.Status);
        Assert.False(string.IsNullOrWhiteSpace(ex.EventId));
        Assert.Same(observerFailure, ex.InnerException);
        Assert.Equal(1, deliveredCalls);

        channel.Verify(c => c.BasicPublishAsync(
            "schemata.events", EventName, true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        localHandler.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, EventPublishStatus.Unroutable)]
    [InlineData(false, EventPublishStatus.BrokerRejected)]
    public async Task Classify_PublishException_By_IsReturn_And_Preserve_Over_Dispose_Failure(
        bool               isReturn,
        EventPublishStatus expectedStatus
    ) {
        var publishError = CreatePublishException(isReturn);
        var channelError = new InvalidOperationException("channel dispose failed");
        var scopeError = new InvalidOperationException("scope dispose failed");
        string? sentId = null;
        var delivered    = 0;
        var observer     = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback(() => delivered++)
                .Returns(Task.CompletedTask);

        var channel = CreatePublishChannelMock();
        channel.Setup(c => c.BasicPublishAsync(
                   It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, props, _, _) => sentId = props.MessageId)
               .Returns(ValueTask.FromException(publishError));
        channel.Setup(c => c.DisposeAsync())
               .Returns(ValueTask.FromException(channelError));

        var connections = CreateConnectionProvider(channel);
        await using var root = BuildProducerHost(connections.Object, s => {
            s.AddSingleton(observer.Object);
            AddScopeDisposalFailure(s, () => scopeError);
        });
        await using var scope = root.CreateAsyncScope();

        var ex = await Assert.ThrowsAsync<EventPublishException>(() =>
            scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new OrderEvent("o-2")));

        Assert.Equal(expectedStatus, ex.Status);
        Assert.NotNull(sentId);
        Assert.Equal(sentId, ex.EventId);
        Assert.Equal(new Exception[] { publishError, channelError, scopeError },
            Assert.IsType<AggregateException>(ex.InnerException).InnerExceptions);
        Assert.Equal(0, delivered);
        channel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Classify_PostSend_Io_Or_Cancellation_As_Unknown_Without_Calling_Delivered_Observers(bool cancelled) {
        Exception sendFailure = cancelled
            ? new OperationCanceledException("cancelled after send")
            : new System.IO.IOException("socket dropped");
        var channelError = new InvalidOperationException("channel dispose failed");
        var scopeError = new InvalidOperationException("scope dispose failed");
        string? sentId = null;
        var delivered = 0;
        var observer  = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback(() => delivered++)
                .Returns(Task.CompletedTask);

        var channel = CreatePublishChannelMock();
        channel.Setup(c => c.BasicPublishAsync(
                   It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, props, _, _) => sentId = props.MessageId)
               .Returns(ValueTask.FromException(sendFailure));
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.FromException(channelError));

        var connections = CreateConnectionProvider(channel);
        await using var root  = BuildProducerHost(connections.Object, s => {
            s.AddSingleton(observer.Object);
            AddScopeDisposalFailure(s, () => scopeError);
        });
        await using var scope = root.CreateAsyncScope();

        var ex = await Assert.ThrowsAsync<EventPublishException>(() =>
            scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new OrderEvent("o-3")));

        Assert.Equal(EventPublishStatus.Unknown, ex.Status);
        Assert.NotNull(sentId);
        Assert.Equal(sentId, ex.EventId);
        Assert.Equal(new Exception[] { sendFailure, channelError, scopeError },
            Assert.IsType<AggregateException>(ex.InnerException).InnerExceptions);
        Assert.Equal(0, delivered);
        channel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Preserve_Causal_Order_Of_Transport_Dispose_Observer_And_Scope_Dispose_Failures_After_Confirm() {
        var channelDisposeError = new InvalidOperationException("channel dispose failed");
        var observerError       = new ApplicationException("delivered observer failed");
        var secondObserverError = new ApplicationException("second delivered observer failed");
        string? sentId = null;
        var scopeDisposeError   = new NotSupportedException("scope dispose failed");
        var callOrder           = new List<string>();

        var firstObserver = new Mock<IEventLifecycleObserver>();
        firstObserver.SetupGet(o => o.Order).Returns(1);
        firstObserver.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                     .Returns(Task.CompletedTask);
        firstObserver.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                     .Returns(() => {
                         callOrder.Add("observer-1");
                         return Task.FromException(observerError);
                     });

        var secondObserver = new Mock<IEventLifecycleObserver>();
        secondObserver.SetupGet(o => o.Order).Returns(2);
        secondObserver.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                      .Returns(Task.CompletedTask);
        secondObserver.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                      .Returns(() => {
                          callOrder.Add("observer-2");
                          return Task.FromException(secondObserverError);
                      });

        var channel = CreatePublishChannelMock();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, props, _, _) => sentId = props.MessageId)
               .Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.DisposeAsync()).Returns(() => {
            callOrder.Add("channel-dispose");
            return ValueTask.FromException(channelDisposeError);
        });

        var connections = CreateConnectionProvider(channel);
        await using var root = BuildProducerHost(connections.Object, s => {
            s.AddSingleton(secondObserver.Object).AddSingleton(firstObserver.Object);
            AddScopeDisposalFailure(s, () => {
                callOrder.Add("scope-dispose");
                return scopeDisposeError;
            });
        });

        await using var scope = root.CreateAsyncScope();
        var ex = await Assert.ThrowsAsync<EventPublishException>(() =>
            scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new OrderEvent("o-4")));

        Assert.Equal(EventPublishStatus.Confirmed, ex.Status);
        Assert.NotNull(sentId);
        Assert.Equal(sentId, ex.EventId);
        var aggregate = Assert.IsType<AggregateException>(ex.InnerException);
        Assert.Equal(new Exception[] { channelDisposeError, observerError, secondObserverError, scopeDisposeError }, aggregate.InnerExceptions);
        channel.Verify(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(new[] { "channel-dispose", "observer-1", "observer-2", "scope-dispose" }, callOrder);
    }

    private static void AddScopeDisposalFailure(IServiceCollection services, Func<Exception> failure) {
        var advisor = new Mock<IEventPublishAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext advice, EventContext _, CancellationToken _) => {
                   advice.ServiceProvider.GetRequiredService<ThrowingAsyncDisposable>();
                   return Task.FromResult(AdviseResult.Continue);
               });
        services.AddSingleton(advisor.Object);
        services.AddScoped(_ => new ThrowingAsyncDisposable(failure));
    }

    [Fact]
    public async Task PreSend_Preparation_And_Cancellation_Propagate_Raw_Errors_Not_EventPublishException() {
        var prepError = new InvalidOperationException("exchange declare failed");
        var channel   = CreatePublishChannelMock();
        channel.Setup(c => c.ExchangeDeclareAsync(
                   It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                   It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(prepError);

        var connections = CreateConnectionProvider(channel);
        await using var root  = BuildProducerHost(connections.Object, _ => { });
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        // Exchange declaration failure propagates unwrapped and cleans up channel.
        Assert.Same(prepError, await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new OrderEvent("o-5"))));
        channel.Verify(c => c.DisposeAsync(), Times.Once);

        // Pre-send cancellation propagates unwrapped without opening a connection.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var strictConnections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        await using var cancelRoot  = BuildProducerHost(strictConnections.Object, _ => { });
        await using var cancelScope = cancelRoot.CreateAsyncScope();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelScope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new OrderEvent("o-6"), cts.Token));
        strictConnections.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Serialize_Derived_Runtime_Type_Once_And_RoundTrip_MessageId_Correlation_Source_And_Context() {
        BasicProperties? capturedProps = null;
        byte[]?          capturedBody  = null;
        string?          capturedKey   = null;

        var channel = CreatePublishChannelMock();
        channel.Setup(c => c.BasicPublishAsync(
                   "schemata.events",
                   It.IsAny<string>(),
                   true,
                   It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(),
                   It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                   (_, key, _, props, body, _) => {
                       capturedKey   = key;
                       capturedProps = props;
                       capturedBody  = body.ToArray();
                   })
               .Returns(ValueTask.CompletedTask);

        // Publish observer also reads GetPayload() to verify single serialization!
        byte[]? observerBody = null;
        var publishObserver = new Mock<IEventLifecycleObserver>();
        publishObserver.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                       .Callback<EventContext, CancellationToken>((ctx, _) => observerBody = ctx.GetPayload().ToArray())
                       .Returns(Task.CompletedTask);
        publishObserver.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                       .Returns(Task.CompletedTask);

        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(p => p.Capture(It.IsAny<IDictionary<string, string?>>(), It.IsAny<IServiceProvider>()))
                  .Callback<IDictionary<string, string?>, IServiceProvider>((items, _) => items["trace-tag"] = "tr-99");

        var connections = CreateConnectionProvider(channel);
        await using var producerRoot = BuildProducerHost(connections.Object, s => {
            s.AddSingleton(publishObserver.Object);
            s.AddSingleton(propagator.Object);
        }, b => b.RegisterEvent<DerivedOrderEvent>("orders/derived"));

        var stamp         = Guid.NewGuid();
        var sourceEntity  = new SampleSource("orders/o-42", stamp);
        var derivedEvent  = new DerivedOrderEvent("o-42", "express");
        var correlation   = new Dictionary<string, string>(StringComparer.Ordinal) { ["order"] = "o-42", ["Region"] = "us" };

        await using (var scope = producerRoot.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IEventBus>()
                       .PublishAsync<IEvent>(derivedEvent, sourceEntity, correlation);
        }

        Assert.Equal(1, derivedEvent.Reads);
        Assert.Equal("orders/derived", capturedKey);
        Assert.NotNull(capturedProps);
        Assert.NotNull(capturedBody);
        Assert.Equal(observerBody, capturedBody);
        Assert.Equal("application/json", capturedProps.ContentType);
        Assert.Equal(DeliveryModes.Persistent, capturedProps.DeliveryMode);
        Assert.Equal("orders/derived", capturedProps.Type);
        Assert.False(string.IsNullOrWhiteSpace(capturedProps.MessageId));
        Assert.Null(capturedProps.CorrelationId);

        // Deliver the exact captured wire message into a fresh consumer host and verify round-trip!
        EventContext?               consumedContext = null;
        DerivedOrderEvent?          receivedEvent   = null;
        string?                     restoredTrace   = null;
        var consumeObserver = new Mock<IEventLifecycleObserver>();
        consumeObserver.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                       .Callback<EventContext, EventConsumption, CancellationToken>((ctx, _, _) => consumedContext = ctx)
                       .Returns(Task.CompletedTask);
        var consumeHandler = new Mock<IEventHandler<DerivedOrderEvent>>();
        consumeHandler.Setup(h => h.HandleAsync(It.IsAny<DerivedOrderEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                      .Callback<DerivedOrderEvent, IReadOnlyList<EventSubscriptionMatch>, AdviceContext, CancellationToken>((ev, _, _, _) => receivedEvent = ev)
                      .Returns(Task.CompletedTask);
        var restorePropagator = new Mock<IMessageContextPropagator>();
        restorePropagator.Setup(p => p.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
                         .Callback<IReadOnlyDictionary<string, string?>, IServiceProvider, CancellationToken>((items, _, _) => items.TryGetValue("trace-tag", out restoredTrace))
                         .Returns(ValueTask.CompletedTask);

        var consumerReady      = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumerChannel    = RabbitMqConsumerHostShould.CreateChannelMock(consumerReady);
        var consumerConnection = new Mock<IConnection>();
        consumerConnection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                          .ReturnsAsync(consumerChannel.Object);
        var consumerConnections = new Mock<IRabbitMqConnectionProvider>();
        consumerConnections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                           .Returns(new ValueTask<IConnection>(consumerConnection.Object));

        var consumerServices = new ServiceCollection();
        var consumerBuilder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        consumerBuilder.UseEvent()
                       .RegisterEvent<DerivedOrderEvent>("orders/derived");
        consumerBuilder.Invoke(consumerServices);
        consumerServices.AddSingleton(consumeObserver.Object);
        consumerServices.AddSingleton(consumeHandler.Object);
        consumerServices.AddSingleton(restorePropagator.Object);

        await using var consumerRoot = consumerServices.BuildServiceProvider();
        using var host = new RabbitMqConsumerHost(
            consumerRoot,
            consumerConnections.Object,
            RabbitMqConsumerHostShould.CreateOptions("orders.derived", ["orders/derived"]),
            consumerRoot.GetRequiredService<IOptions<JsonSerializerOptions>>());
        await host.StartAsync(CancellationToken.None);
        var basicConsumer = await consumerReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await basicConsumer.HandleBasicDeliverAsync(
            "c", 1, false, "schemata.events", capturedKey!, capturedProps, capturedBody, CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        consumerChannel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(receivedEvent);
        Assert.Equal("o-42", receivedEvent.OrderId);
        Assert.Equal("express", receivedEvent.Tier);
        Assert.NotNull(consumedContext);
        Assert.Equal(capturedProps.MessageId, consumedContext.EventId);
        Assert.Equal("orders/derived", consumedContext.EventType);
        Assert.Equal("o-42", consumedContext.Correlation["order"]);
        Assert.Equal("us", consumedContext.Correlation["Region"]);
        Assert.False(consumedContext.Correlation.ContainsKey("region"));
        Assert.NotNull(consumedContext.Source);
        Assert.Equal("orders/o-42", consumedContext.Source.CanonicalName);
        Assert.Equal(stamp, consumedContext.Source.Timestamp);
        Assert.Equal("tr-99", restoredTrace);
    }

    private static ServiceProvider BuildProducerHost(
        IRabbitMqConnectionProvider             connections,
        Action<IServiceCollection>              configureServices,
        Action<Schemata.Event.Foundation.Builders.EventBuilder>? configureEvent = null
    ) {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var events   = builder.UseEvent()
                              .RegisterEvent<OrderEvent>(EventName)
                              .UseProducer(p => p.UseRabbitMq());
        configureEvent?.Invoke(events);
        builder.Invoke(services);
        services.AddSingleton(connections);
        configureServices(services);
        return services.BuildServiceProvider();
    }

    private static Mock<IRabbitMqConnectionProvider> CreateConnectionProvider(Mock<IChannel> channel) {
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        return connections;
    }

    private static Mock<IChannel> CreatePublishChannelMock() {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.ExchangeDeclareAsync(
                   It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                   It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicPublishAsync(
                   It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel;
    }

    private static PublishException CreatePublishException(bool isReturn) {
        foreach (var ctor in typeof(PublishException).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) {
            var parameters = ctor.GetParameters();
            object?[]? args = parameters.Length switch {
                2 when parameters[0].ParameterType == typeof(ulong) && parameters[1].ParameterType == typeof(bool)
                    => [1UL, isReturn],
                2 when parameters[0].ParameterType == typeof(bool) && parameters[1].ParameterType == typeof(ulong)
                    => [isReturn, 1UL],
                3 when parameters[0].ParameterType == typeof(string) && parameters[1].ParameterType == typeof(ulong) && parameters[2].ParameterType == typeof(bool)
                    => ["publish failed", 1UL, isReturn],
                3 when parameters[0].ParameterType == typeof(ulong) && parameters[1].ParameterType == typeof(bool) && parameters[2].ParameterType == typeof(string)
                    => [1UL, isReturn, "publish failed"],
                3 when parameters[0].ParameterType == typeof(bool) && parameters[1].ParameterType == typeof(ulong) && parameters[2].ParameterType == typeof(string)
                    => [isReturn, 1UL, "publish failed"],
                _ => null,
            };

            if (args is not null) {
                var instance = (PublishException)ctor.Invoke(args);
                Assert.Equal(isReturn, instance.IsReturn);
                return instance;
            }
        }

        throw new InvalidOperationException("Unable to construct RabbitMQ.Client.Exceptions.PublishException.");
    }

    public class OrderEvent(string orderId) : IEvent
    {
        public string OrderId { get; } = orderId;
    }

    public sealed class DerivedOrderEvent : OrderEvent
    {
        private readonly string _tier;
        private int             _reads;

        public DerivedOrderEvent(string orderId, string tier) : base(orderId) { _tier = tier; }

        [System.Text.Json.Serialization.JsonIgnore]
        public int Reads => _reads;

        public string Tier {
            get {
                _reads++;
                return _tier;
            }
        }
    }

    private sealed class SampleSource(string canonicalName, Guid timestamp) : ICanonicalName, IConcurrency
    {
        public string? Name          { get; set; } = canonicalName;
        public string? CanonicalName { get; set; } = canonicalName;
        public Guid    Timestamp     { get; set; } = timestamp;
    }

    private sealed class ThrowingAsyncDisposable(Func<Exception> create) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(create());
    }
}
