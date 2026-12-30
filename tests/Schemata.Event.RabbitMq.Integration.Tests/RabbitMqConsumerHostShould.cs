using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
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

namespace Schemata.Event.RabbitMq.Integration.Tests;

public class RabbitMqConsumerHostShould
{
    private const string QueueName  = "sample.worker";
    private const string SampleName = "sample";
    private const string OtherName  = "other";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Layer", "Integration")]
    public async Task Settlement_Failure_Disposes_Current_Channel_And_Reconnects(bool acknowledge) {
        var failure = new InvalidOperationException("settlement failed");
        var ready1  = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2  = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = CreateChannelMock(ready1);
        channel.Setup(value => value.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>())).Throws(failure);
        channel.Setup(value => value.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>())).Throws(failure);
        var channel2   = CreateChannelMock(ready2);
        var connection = new Mock<IConnection>();
        connection.SetupSequence(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object)
                  .ReturnsAsync(channel2.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(SampleName)).Returns(acknowledge ? typeof(SampleEvent) : null);
        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();
        var options = CreateOptions(QueueName, [SampleName]);
        options.ReconnectInitialDelayMs = 5;
        options.ReconnectMaxDelayMs     = 20;
        using var host = new RabbitMqConsumerHost(services, connections.Object, options,
            Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleBasicDeliverAsync(
            "consumer", 1, false, "events", SampleName, new BasicProperties { MessageId = "evt-1" }, "{}"u8.ToArray(), CancellationToken.None)));
        await ready2.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await host.StopAsync(CancellationToken.None);

        channel.Verify(value => value.DisposeAsync(), Times.Once);
        channel2.Verify(value => value.DisposeAsync(), Times.Once);
        if (acknowledge) channel.Verify(value => value.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
        else channel.Verify(value => value.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Closed_Or_Cancelled_Consumer_Unsubscribes_Disposes_And_Reconnects(bool cancelled) {
        var ready1 = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2 = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncEventHandler<ShutdownEventArgs>? shutdown1 = null;

        var channel1 = CreateChannelMock(ready1);
        channel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdown1 = h);
        var channel2 = CreateChannelMock(ready2);

        var connection = new Mock<IConnection>();
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel1.Object)
                  .ReturnsAsync(channel2.Object);

        var attempts    = 0;
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(() => {
                       var attempt = Interlocked.Increment(ref attempts);
                       if (attempt == 1) {
                           return ValueTask.FromException<IConnection>(new InvalidOperationException("transient"));
                       }

                       return ValueTask.FromResult(connection.Object);
                   });

        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(),
            It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object)
            .AddSingleton(handler.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();
        var options = CreateOptions(QueueName, [SampleName]);
        options.ReconnectInitialDelayMs = 5;
        options.ReconnectMaxDelayMs     = 20;
        using var host = new RabbitMqConsumerHost(services, connections.Object, options,
            Options.Create(new JsonSerializerOptions()));

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(shutdown1);

        if (cancelled) {
            await consumer.HandleBasicConsumeOkAsync("consumer", CancellationToken.None);
            await consumer.HandleBasicCancelAsync("consumer", CancellationToken.None);
        } else {
            await shutdown1(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
        }

        var replacement = await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Deliver(consumer, 11).WaitAsync(TimeSpan.FromSeconds(5));
        await Deliver(replacement, 12).WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, attempts);
        handler.Verify(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(),
            It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
        channel1.Verify(value => value.BasicAckAsync(11, false, It.IsAny<CancellationToken>()), Times.Never);
        channel2.Verify(value => value.BasicAckAsync(12, false, It.IsAny<CancellationToken>()), Times.Once);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        channel1.VerifyRemove(c => c.ChannelShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        connection.VerifyRemove(c => c.ConnectionShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.AtLeastOnce);
        channel1.Verify(c => c.DisposeAsync(), Times.Once);
        channel2.Verify(c => c.DisposeAsync(), Times.Once);

        Task Deliver(IAsyncBasicConsumer receiver, ulong tag) => receiver.HandleBasicDeliverAsync(
            "consumer", tag, false, "events", SampleName,
            new BasicProperties { MessageId = $"evt-{tag}" }, "{}"u8.ToArray(), CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Correlated_Event_Uses_The_Execution_Deadline_For_Subscribers(bool cancelled) {
        using var deadline = new CancellationTokenSource();
        var owned   = new Mock<IAsyncDisposable>();
        var advisor = new Mock<IEventConsumeAdvisor>();
        var effective = default(CancellationToken);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
            .Returns((AdviceContext advice, EventContext _, IReadOnlyList<EventSubscriptionMatch> _, CancellationToken token) => {
                advice.ServiceProvider.GetRequiredService<IAsyncDisposable>();
                effective = token;
                return Task.FromResult(AdviseResult.Continue);
            });
        var observed = new TaskCompletionSource<EventContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((context, _, _) => observed.TrySetResult(context))
                .Returns(Task.CompletedTask);
        var handler     = new Mock<IEventHandler<SampleEvent>>();
        var handledWith = default(CancellationToken);
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns((SampleEvent _, IReadOnlyList<EventSubscriptionMatch> _, AdviceContext _, CancellationToken token) => {
                   handledWith = token;
                   if (cancelled) deadline.Cancel();
                   token.ThrowIfCancellationRequested();
                   return Task.CompletedTask;
               });
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);

        var ready      = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel    = CreateChannelMock(ready);
        var connection = new Mock<IConnection>();
        connection.Setup(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton(handler.Object).AddSingleton(observer.Object).AddSingleton(advisor.Object)
            .AddScoped(_ => owned.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new EventDeadlineRunner(
                    provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token))
            .BuildServiceProvider();
        using var host = new RabbitMqConsumerHost(services, connections.Object, CreateOptions(QueueName, [SampleName]),
            Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await consumer.HandleBasicDeliverAsync(
            "consumer",
            1,
            false,
            "events",
            SampleName,
            new BasicProperties { MessageId = "evt-1" },
            JsonSerializer.SerializeToUtf8Bytes(new SampleEvent()),
            CancellationToken.None);

        var context = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        Assert.Equal("evt-1", context.EventId);
        Assert.Equal(deadline.Token, effective);
        Assert.Equal(deadline.Token, handledWith);
        owned.Verify(value => value.DisposeAsync(), Times.Once);
        if (cancelled) {
            channel.Verify(value => value.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
            channel.Verify(value => value.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        } else {
            channel.Verify(value => value.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
            channel.Verify(value => value.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [Trait("Layer", "Integration")]
    public async Task Consume_Failures_Reach_Observers_In_Order_And_Nack_Once(bool advisorThrows, bool trailingObserverEnabled) {
        var failure               = new InvalidOperationException("delivery failed");
        var firstObserverFailure  = new InvalidOperationException("first observer failed");
        var secondObserverFailure = new InvalidOperationException("second observer failed");
        var order                 = new List<string>();
        var observed              = new TaskCompletionSource<EventConsumption>(TaskCreationOptions.RunContinuationsAsynchronously);
        var advisor               = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Returns(() => {
                   order.Add("advisor");
                   return advisorThrows ? Task.FromException<AdviseResult>(failure) : Task.FromResult(AdviseResult.Continue);
               });
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => {
                    order.Add("observer");
                    observed.TrySetResult(result);
                }).Returns(Task.CompletedTask);
        observer.SetupGet(value => value.Order).Returns(3);
        var firstObserver = new Mock<IEventLifecycleObserver>();
        firstObserver.SetupGet(value => value.Order).Returns(1);
        firstObserver.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                     .Returns(() => {
                         order.Add("first");
                         return Task.FromException(firstObserverFailure);
                     });
        var secondObserver = new Mock<IEventLifecycleObserver>();
        secondObserver.SetupGet(value => value.Order).Returns(2);
        secondObserver.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                      .Returns(() => {
                          order.Add("second");
                          return Task.FromException(secondObserverFailure);
                      });
        EventConsumption? trailingOutcome = null;
        var trailingObserver = new Mock<IEventLifecycleObserver>();
        trailingObserver.SetupGet(value => value.Order).Returns(SchemataConstants.Orders.Max);
        trailingObserver.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                        .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => {
                            trailingOutcome = result;
                            order.Add("trailing");
                        }).Returns(Task.CompletedTask);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns(() => {
                   order.Add("handler");
                   return Task.FromException(failure);
               });
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var ready      = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel    = CreateChannelMock(ready);
        var connection = new Mock<IConnection>();
        connection.Setup(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        var registrations = new ServiceCollection();
        if (trailingObserverEnabled) {
            registrations.AddSingleton(trailingObserver.Object);
        }

        await using var services = registrations.AddSingleton(observer.Object)
            .AddSingleton(secondObserver.Object).AddSingleton(firstObserver.Object)
            .AddSingleton<IEventConsumeAdvisor>(advisor.Object)
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton(handler.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, ObservingScopeRunner>().BuildServiceProvider();
        using var host = new RabbitMqConsumerHost(services, connections.Object, CreateOptions(QueueName, [SampleName]),
            Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await consumer.HandleBasicDeliverAsync("consumer", 1, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-advisor" },
            JsonSerializer.SerializeToUtf8Bytes(new SampleEvent()), CancellationToken.None);

        var outcome = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await host.StopAsync(CancellationToken.None);

        Assert.Equal(EventConsumptionStatus.Failed, outcome.Status);
        var accumulated = Assert.IsType<AggregateException>(outcome.Error);
        Assert.Equal(new[] { failure, firstObserverFailure, secondObserverFailure }, accumulated.Flatten().InnerExceptions);

        var expected = new List<string> { "advisor" };
        if (!advisorThrows) expected.Add("handler");
        expected.AddRange(["first", "second", "observer"]);
        if (trailingObserverEnabled) {
            expected.Add("trailing");
            Assert.NotNull(trailingOutcome);
            Assert.Equal(EventConsumptionStatus.Failed, trailingOutcome.Status);
        }

        Assert.Equal(expected, order);
        var runner  = Assert.IsType<ObservingScopeRunner>(services.GetRequiredService<IMessageExecutionScopeRunner>());
        var escaped = Assert.IsType<AggregateException>(runner.Failure);
        Assert.Equal(new[] { failure, firstObserverFailure, secondObserverFailure }, escaped.InnerExceptions);
        channel.Verify(value => value.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(value => value.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Settle_Only_Validated_Deliveries_In_Their_Configured_Scope(bool mismatchedContract) {
        var outcomes        = new List<(EventContext Context, EventConsumption Result)>();
        var generalCalls    = 0;
        var advisorCalls    = 0;
        var sourceCalls     = 0;
        var observer        = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((ctx, res, _) => outcomes.Add((ctx, res)))
                .Returns(Task.CompletedTask);
        var generalHandler = new Mock<IEventHandler<IEvent>>();
        generalHandler.Setup(h => h.HandleAsync(It.IsAny<IEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                      .Callback(() => generalCalls++)
                      .Returns(Task.CompletedTask);
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Callback(() => advisorCalls++)
               .ReturnsAsync(AdviseResult.Continue);
        var source = new Mock<IEventSubscriptionSource>();
        source.Setup(s => s.MatchAsync(It.IsAny<EventConsumptionScope>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
              .Callback(() => sourceCalls++)
              .ReturnsAsync(Array.Empty<EventSubscriptionMatch>());

        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(r => r.Resolve(OtherName)).Returns(typeof(OtherEvent));
        registry.Setup(r => r.GetRouting(It.IsAny<Type>())).Returns(EventRouting.Broadcast);

        var ready      = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel    = CreateChannelMock(ready);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddSingleton(observer.Object)
            .AddSingleton(generalHandler.Object)
            .AddSingleton(advisor.Object)
            .AddSingleton(source.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();

        var scope = new EventConsumptionScope("orders.worker", new HashSet<string>(StringComparer.Ordinal) { "flow" });
        var json = new JsonSerializerOptions();
        if (mismatchedContract) json.Converters.Add(new SubstitutingConverter());
        using var host = new RabbitMqConsumerHost(services, connections.Object,
            CreateOptions("orders.worker", mismatchedContract ? [OtherName] : [SampleName]), Options.Create(json), scope);
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (mismatchedContract) {
            await consumer.HandleBasicDeliverAsync("c", 1, false, "events", SampleName,
                new BasicProperties { MessageId = "evt-wrong-clr-type" }, "{}"u8.ToArray(), CancellationToken.None);
            await host.StopAsync(CancellationToken.None);

            Assert.Equal(EventConsumptionStatus.Rejected, Assert.Single(outcomes).Result.Status);
            Assert.Equal(0, generalCalls);
            Assert.Equal(0, advisorCalls);
            Assert.Equal(0, sourceCalls);
            channel.Verify(c => c.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
            channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()), Times.Never);
            return;
        }

        var ignoredBody = "{}"u8.ToArray();
        var rejectedBody = "not-json"u8.ToArray();
        var processedBody = "{}"u8.ToArray();

        // 1. Valid out-of-scope event -> Ignored + ACK; general handler, advisor, and subscription source stay untouched.
        await consumer.HandleBasicDeliverAsync("c", 1, false, "events", OtherName,
            new BasicProperties { MessageId = "evt-out-of-scope", Type = OtherName, ContentType = "application/json" },
            ignoredBody, CancellationToken.None);
        Array.Fill(ignoredBody, (byte)0);
        Assert.Equal(0, generalCalls);
        Assert.Equal(0, advisorCalls);
        Assert.Equal(0, sourceCalls);
        channel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);

        // 2. Invalid JSON payload on out-of-scope event -> Rejected + NACK (must NOT be ignored!).
        await consumer.HandleBasicDeliverAsync("c", 2, false, "events", OtherName,
            new BasicProperties { MessageId = "evt-bad-json" },
            rejectedBody, CancellationToken.None);
        Array.Fill(rejectedBody, (byte)0);
        channel.Verify(c => c.BasicNackAsync(2, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 3. Empty payload on out-of-scope event -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 3, false, "events", OtherName,
            new BasicProperties { MessageId = "evt-empty" },
            ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(3, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 4. Unknown event routing key -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 4, false, "events", "unknown/event",
            new BasicProperties { MessageId = "evt-unknown" },
            "{}"u8.ToArray(), CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(4, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 5. Missing MessageId (even with CorrelationId present) -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 5, false, "events", SampleName,
            new BasicProperties { CorrelationId = "legacy-corr-only" },
            "{}"u8.ToArray(), CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(5, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 6. Conflicting Type metadata -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 6, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-type-mismatch", Type = OtherName },
            "{}"u8.ToArray(), CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(6, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 7. Conflicting ContentType metadata -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 7, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-ct-mismatch", ContentType = "text/plain" },
            "{}"u8.ToArray(), CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(7, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 8. Malformed source snapshot header -> Rejected + NACK.
        await consumer.HandleBasicDeliverAsync("c", 8, false, "events", SampleName,
            new BasicProperties {
                MessageId = "evt-bad-src",
                Headers   = new Dictionary<string, object?> { [EventCorrelationHeaders.SourceTimestampHeader] = Encoding.UTF8.GetBytes("not-a-guid") },
            },
            "{}"u8.ToArray(), CancellationToken.None);
        channel.Verify(c => c.BasicNackAsync(8, false, false, It.IsAny<CancellationToken>()), Times.Once);

        // 9. Valid in-scope event -> Processed + ACK; advisor, subscription source, and general handler all execute.
        await consumer.HandleBasicDeliverAsync("c", 9, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-valid", Type = SampleName, ContentType = "application/json; charset=utf-8" },
            processedBody, CancellationToken.None);
        Array.Fill(processedBody, (byte)0);
        await host.StopAsync(CancellationToken.None);

        Assert.Equal(1, generalCalls);
        Assert.Equal(1, advisorCalls);
        Assert.Equal(1, sourceCalls);
        channel.Verify(c => c.BasicAckAsync(9, false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(9, outcomes.Count);
        Assert.Equal(EventConsumptionStatus.Ignored, outcomes[0].Result.Status);
        Assert.Equal("orders.worker", outcomes[0].Result.Group);
        for (var i = 1; i <= 7; i++) {
            Assert.Equal(EventConsumptionStatus.Rejected, outcomes[i].Result.Status);
            Assert.NotNull(outcomes[i].Result.Error);
        }

        Assert.Equal(EventConsumptionStatus.Processed, outcomes[8].Result.Status);
        Assert.Equal("{}"u8.ToArray(), outcomes[0].Context.GetPayload().ToArray());
        Assert.Equal("not-json"u8.ToArray(), outcomes[1].Context.GetPayload().ToArray());
        Assert.Equal("{}"u8.ToArray(), outcomes[8].Context.GetPayload().ToArray());
    }

    [Fact]
    public async Task Stop_Cancels_An_In_Flight_Handler_Without_Settling_Its_Delivery() {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ready = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = CreateChannelMock(ready);
        var connection = new Mock<IConnection>();
        connection.Setup(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(),
                    It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns(async (SampleEvent _, IReadOnlyList<EventSubscriptionMatch> _, AdviceContext _, CancellationToken ct) => {
                   using var registration = ct.Register(() => canceled.TrySetResult());
                   entered.SetResult();
                   await canceled.Task.WaitAsync(timeout.Token);
                   ct.ThrowIfCancellationRequested();
               });
        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton(handler.Object)
                                  .AddSingleton<EventConsumer>()
                                  .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
                                  .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                  .BuildServiceProvider();
        var options = CreateOptions(QueueName, [SampleName]);
        using var host = new RabbitMqConsumerHost(services, connections.Object, options, Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(timeout.Token);
        Task? delivery = null;
        try {
            var consumer = await ready.Task.WaitAsync(timeout.Token);
            delivery = consumer.HandleBasicDeliverAsync("consumer", 17, false, options.ExchangeName, SampleName,
                new BasicProperties { MessageId = "in-flight" }, "{}"u8.ToArray(), CancellationToken.None);
            await entered.Task.WaitAsync(timeout.Token);
        } finally {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await host.StopAsync(shutdown.Token);
            if (delivery is not null) await delivery.WaitAsync(shutdown.Token);
        }

        Assert.True(canceled.Task.IsCompletedSuccessfully);
        channel.Verify(value => value.BasicAckAsync(17, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        channel.Verify(value => value.BasicNackAsync(17, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Wait_For_Scope_Disposal_Before_Ack_And_Do_Not_Ack_Old_Tag_On_Replacement_Channel() {
        var disposalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate            = new GatedScopeDisposable(() => disposalEntered, () => releaseDisposal);

        AsyncEventHandler<ShutdownEventArgs>? shutdown1 = null;
        var ready1   = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2   = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel1 = CreateChannelMock(ready1);
        channel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdown1 = h);
        var channel2   = CreateChannelMock(ready2);
        var connection = new Mock<IConnection>();
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel1.Object)
                  .ReturnsAsync(channel2.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(r => r.Resolve(SampleName)).Returns(typeof(SampleEvent));
        registry.Setup(r => r.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);

        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object)
            .AddSingleton<EventConsumer>()
            .AddScoped<IEventHandler<SampleEvent>>(sp => {
                sp.GetRequiredService<GatedScopeDisposable>();
                return handler.Object;
            })
            .AddScoped(_ => gate)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();

        var options = CreateOptions(QueueName, [SampleName]);
        options.ReconnectInitialDelayMs = 5;
        options.ReconnectMaxDelayMs     = 20;
        using var host = new RabbitMqConsumerHost(services, connections.Object, options,
            Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer1 = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Delivery 1: verify ACK is NOT issued until scope disposal completes.
        var deliver1 = consumer1.HandleBasicDeliverAsync("c", 1, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-1" }, "{}"u8.ToArray(), CancellationToken.None);
        await disposalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        channel1.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Never);

        releaseDisposal.SetResult();
        await deliver1.WaitAsync(TimeSpan.FromSeconds(5));
        channel1.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);

        // Delivery 2: drop channel1 while disposal is paused; host reconnects on channel2;
        // releasing disposal must NOT ACK tag 2 on either channel1 or channel2.
        disposalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var deliver2 = consumer1.HandleBasicDeliverAsync("c", 2, false, "events", SampleName,
            new BasicProperties { MessageId = "evt-2" }, "{}"u8.ToArray(), CancellationToken.None);
        await disposalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(shutdown1);
        await shutdown1(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "dropped"));
        await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        releaseDisposal.SetResult();
        await deliver2.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        channel1.Verify(c => c.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Never);
        channel1.Verify(c => c.BasicNackAsync(2, false, false, It.IsAny<CancellationToken>()), Times.Never);
        channel2.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        channel2.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Isolate_Multiple_RabbitMq_Consumer_Groups_And_Deduplicate_Same_Queue() {
        var matchedScopes = new List<EventConsumptionScope>();
        var source        = new Mock<IEventSubscriptionSource>();
        source.Setup(s => s.MatchAsync(It.IsAny<EventConsumptionScope>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
              .Callback<EventConsumptionScope, string, IReadOnlyDictionary<string, string>, CancellationToken>((sc, _, _, _) => matchedScopes.Add(sc))
              .ReturnsAsync((EventConsumptionScope sc, string ev, IReadOnlyDictionary<string, string> _, CancellationToken _) => [
                  new EventSubscriptionMatch("sub-1", "kind-a", ev, "target-a", null, null),
              ]);
        var dynamicCalls = 0;
        var staticCalls  = 0;
        var dynHandler   = new RecordingDynamicHandler("kind-a", () => dynamicCalls++);
        var staticHandler = new Mock<IEventHandler<OtherEvent>>();
        staticHandler.Setup(h => h.HandleAsync(It.IsAny<OtherEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                     .Callback(() => staticCalls++)
                     .Returns(Task.CompletedTask);

        var readyA   = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyB   = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channelA = CreateChannelMock(readyA);
        var channelB = CreateChannelMock(readyB);
        var connection = new Mock<IConnection>();
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channelA.Object)
                  .ReturnsAsync(channelB.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<SampleEvent>(SampleName)
               .RegisterEvent<OtherEvent>(OtherName)
               .UseConsumer(c => c.UseRabbitMq(o => {
                   o.ExchangeName = "ex-alpha";
                   o.QueueName    = "q-alpha";
                   o.EventNames.Add(SampleName);
               }).MatchDynamic("kind-a"))
               .UseConsumer(c => c.UseRabbitMq(o => {
                   o.ExchangeName = "ex-beta";
                   o.QueueName    = "q-beta";
                   o.EventNames.Add(OtherName);
               }))
               // Repeated registration of q-alpha must deduplicate without breaking q-beta.
               .UseConsumer(c => c.UseRabbitMq(o => {
                   o.ExchangeName = "ex-alpha";
                   o.QueueName    = "q-alpha";
                   o.EventNames.Add(SampleName);
               }));
        builder.Invoke(services);
        services.AddSingleton(connections.Object);
        services.AddSingleton(source.Object);
        services.AddSingleton<IEventHandler<IEvent>>(dynHandler);
        services.AddSingleton(staticHandler.Object);

        await using var root  = services.BuildServiceProvider();
        var             hosts = root.GetServices<IHostedService>().OfType<RabbitMqConsumerHost>().ToList();
        Assert.Equal(2, hosts.Count);

        await hosts[0].StartAsync(CancellationToken.None);
        var consumerA = await readyA.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await hosts[1].StartAsync(CancellationToken.None);
        var consumerB = await readyB.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Group A declares ex-alpha / q-alpha with no DLX arguments and exact binding "sample".
        channelA.Verify(c => c.ExchangeDeclareAsync("ex-alpha", "topic", true, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channelA.Verify(c => c.QueueDeclareAsync("q-alpha", true, false, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channelA.Verify(c => c.QueueBindAsync("q-alpha", "ex-alpha", SampleName, null, false, It.IsAny<CancellationToken>()), Times.Once);

        // Group B declares ex-beta / q-beta with no DLX arguments and exact binding "other".
        channelB.Verify(c => c.ExchangeDeclareAsync("ex-beta", "topic", true, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channelB.Verify(c => c.QueueDeclareAsync("q-beta", true, false, false, null, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channelB.Verify(c => c.QueueBindAsync("q-beta", "ex-beta", OtherName, null, false, It.IsAny<CancellationToken>()), Times.Once);

        // Deliver "sample" to q-alpha -> dynamic matching runs with q-alpha scope and "kind-a".
        await consumerA.HandleBasicDeliverAsync("c", 1, false, "ex-alpha", SampleName,
            new BasicProperties { MessageId = "evt-a" }, "{}"u8.ToArray(), CancellationToken.None);
        Assert.Equal(1, dynamicCalls);
        var seenScope = Assert.Single(matchedScopes);
        Assert.Equal("q-alpha", seenScope.Name);
        Assert.Contains("kind-a", seenScope.SubscriptionKinds);
        channelA.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);

        // Deliver "other" to q-beta -> static handler runs; dynamic source is NOT queried!
        await consumerB.HandleBasicDeliverAsync("c", 2, false, "ex-beta", OtherName,
            new BasicProperties { MessageId = "evt-b" }, "{}"u8.ToArray(), CancellationToken.None);
        Assert.Equal(1, staticCalls);
        Assert.Single(matchedScopes);
        channelB.Verify(c => c.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Once);

        // Deliver "sample" to q-beta -> out of scope -> Ignored + ACK without calling handlers or source.
        await consumerB.HandleBasicDeliverAsync("c", 3, false, "ex-beta", SampleName,
            new BasicProperties { MessageId = "evt-b-ignored" }, "{}"u8.ToArray(), CancellationToken.None);
        Assert.Equal(1, dynamicCalls);
        Assert.Single(matchedScopes);
        channelB.Verify(c => c.BasicAckAsync(3, false, It.IsAny<CancellationToken>()), Times.Once);

        await hosts[0].StopAsync(CancellationToken.None);
        await hosts[1].StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Validate_Consumer_Options_And_Bind_By_Exchange_Type() {
        var builderServices = new ServiceCollection();
        var builder         = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var events          = builder.UseEvent();

        Assert.Throws<ArgumentException>(() => events.UseConsumer(c => c.UseRabbitMq(o => {
            o.EventNames.Add(SampleName);
        })));
        Assert.Throws<ArgumentException>(() => events.UseConsumer(c => c.UseRabbitMq(o => {
            o.QueueName = "q-empty-names";
        })));
        Assert.Throws<ArgumentException>(() => events.UseConsumer(c => c.UseRabbitMq(o => {
            o.QueueName = "q-star";
            o.EventNames.Add("orders.*");
        })));
        Assert.Throws<ArgumentException>(() => events.UseConsumer(c => c.UseRabbitMq(o => {
            o.QueueName = "q-hash";
            o.EventNames.Add("orders.#");
        })));
        Assert.Throws<ArgumentException>(() => events.UseConsumer(c => c.UseRabbitMq(o => {
            o.QueueName    = "q-bad-exchange";
            o.ExchangeType = "x-custom";
            o.EventNames.Add(SampleName);
        })));

        await using var sp = new ServiceCollection()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();

        // Direct binds exact declared names.
        var (directHost, directChannel) = await StartHostAsync(sp, new RabbitMqEventOptions {
            ExchangeName = "ex-direct",
            ExchangeType = "direct",
            QueueName    = "q-direct",
            EventNames   = new HashSet<string>(StringComparer.Ordinal) { SampleName, OtherName },
        });
        directChannel.Verify(c => c.QueueBindAsync("q-direct", "ex-direct", SampleName, null, false, It.IsAny<CancellationToken>()), Times.Once);
        directChannel.Verify(c => c.QueueBindAsync("q-direct", "ex-direct", OtherName, null, false, It.IsAny<CancellationToken>()), Times.Once);
        await directHost.StopAsync(CancellationToken.None);
        directHost.Dispose();

        // Fanout binds once with empty routing key.
        var (fanoutHost, fanoutChannel) = await StartHostAsync(sp, new RabbitMqEventOptions {
            ExchangeName = "ex-fanout",
            ExchangeType = "fanout",
            QueueName    = "q-fanout",
            EventNames   = new HashSet<string>(StringComparer.Ordinal) { SampleName, OtherName },
        });
        fanoutChannel.Verify(c => c.QueueBindAsync("q-fanout", "ex-fanout", string.Empty, null, false, It.IsAny<CancellationToken>()), Times.Once);
        fanoutChannel.Verify(c => c.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), SampleName, It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        await fanoutHost.StopAsync(CancellationToken.None);
        fanoutHost.Dispose();

        // Headers performs no auto-binding (deployer defines headers bindings).
        var (headersHost, headersChannel) = await StartHostAsync(sp, new RabbitMqEventOptions {
            ExchangeName = "ex-headers",
            ExchangeType = "headers",
            QueueName    = "q-headers",
            EventNames   = new HashSet<string>(StringComparer.Ordinal) { SampleName },
        });
        headersChannel.Verify(c => c.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        await headersHost.StopAsync(CancellationToken.None);
        headersHost.Dispose();
    }

    private static async Task<(RabbitMqConsumerHost Host, Mock<IChannel> Channel)> StartHostAsync(
        IServiceProvider     services,
        RabbitMqEventOptions options
    ) {
        var ready      = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel    = CreateChannelMock(ready);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        var host = new RabbitMqConsumerHost(services, connections.Object, options, Options.Create(new JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return (host, channel);
    }

    internal static RabbitMqEventOptions CreateOptions(string queueName, IEnumerable<string> eventNames) {
        var options = new RabbitMqEventOptions { QueueName = queueName };
        foreach (var name in eventNames) {
            options.EventNames.Add(name);
        }

        return options;
    }

    internal static Mock<IChannel> CreateChannelMock(TaskCompletionSource<IAsyncBasicConsumer> ready) {
        var channel = new Mock<IChannel>();
        channel.Setup(value => value.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(value => value.QueueDeclareAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("events", 0, 0));
        channel.Setup(value => value.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(value => value.BasicQosAsync(It.IsAny<uint>(), It.IsAny<ushort>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(value => value.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                (_, _, _, _, _, _, consumer, _) => ready.TrySetResult(consumer)).ReturnsAsync("consumer");
        channel.Setup(value => value.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(ValueTask.CompletedTask);
        channel.Setup(value => value.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(ValueTask.CompletedTask);
        channel.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel;
    }

    private sealed class ObservingScopeRunner(IMessageExecutionScopeFactory scopes) : IMessageExecutionScopeRunner
    {
        public Exception? Failure { get; private set; }

        public async ValueTask<T> RunAsync<T>(MessageContext? context,
            Func<IServiceProvider, CancellationToken, ValueTask<T>> work, CancellationToken ct = default) {
            try {
                return await new MessageExecutionScopeRunner(scopes).RunAsync(context, work, ct);
            } catch (Exception error) {
                Failure = error;
                throw;
            }
        }
    }

    private sealed class GatedScopeDisposable(
        Func<TaskCompletionSource> onEnter,
        Func<TaskCompletionSource> onRelease
    ) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() {
            onEnter().TrySetResult();
            await onRelease().Task;
        }
    }

    private sealed class RecordingDynamicHandler(string kind, Action onHandle) : IEventHandler<IEvent>, IDynamicEventHandler
    {
        public string SubscriptionKind => kind;

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            onHandle();
            return Task.CompletedTask;
        }
    }

    private sealed class SubstitutingConverter : JsonConverter<SampleEvent>
    {
        public override SampleEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            reader.Skip();
            return new DerivedEvent();
        }

        public override void Write(Utf8JsonWriter writer, SampleEvent value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed class DerivedEvent : SampleEvent;

    public class SampleEvent : IEvent;

    public sealed class OtherEvent : IEvent;
}
