using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Advice;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Observers;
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

public class RabbitMqConsumerHostShould
{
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
        var channel2 = CreateChannelMock(ready2);
        var connection = new Mock<IConnection>();
        connection.SetupSequence(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object)
                  .ReturnsAsync(channel2.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve("sample")).Returns(acknowledge ? typeof(SampleEvent) : null);
        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(value => value.ListAsync(
            It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(EmptySubscriptions());
        await using var services = new ServiceCollection().AddSingleton(registry.Object).AddSingleton(subscriptions.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>().AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>().BuildServiceProvider();
        var options = Options.Create(new RabbitMqEventOptions { ReconnectInitialDelayMs = 5, ReconnectMaxDelayMs = 20 });
        using var host = new RabbitMqConsumerHost(services, connections.Object, options,
            Options.Create(new System.Text.Json.JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleBasicDeliverAsync(
            "consumer", 1, false, "events", "sample", new BasicProperties(), "{}"u8.ToArray(), CancellationToken.None)));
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
        channel1.SetupGet(c => c.IsOpen).Returns(true);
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

        await using var services = new ServiceCollection()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider();
        var options = Options.Create(new RabbitMqEventOptions { ReconnectInitialDelayMs = 5, ReconnectMaxDelayMs = 20 });
        using var host = new RabbitMqConsumerHost(services, connections.Object, options,
            Options.Create(new System.Text.Json.JsonSerializerOptions()));

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(shutdown1);

        if (cancelled) {
            await consumer.HandleBasicConsumeOkAsync("consumer", CancellationToken.None);
            await consumer.HandleBasicCancelAsync("consumer", CancellationToken.None);
            Assert.True(channel1.Object.IsOpen);
        } else {
            await shutdown1(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
        }
        await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        channel1.VerifyRemove(c => c.ChannelShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        connection.VerifyRemove(c => c.ConnectionShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.AtLeastOnce);
        channel1.Verify(c => c.DisposeAsync(), Times.Once);
        channel2.Verify(c => c.DisposeAsync(), Times.Once);
    }

    private static Mock<IChannel> CreateChannelMock(TaskCompletionSource<IAsyncBasicConsumer> ready) {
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
        channel.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Correlated_Event_Uses_The_Execution_Deadline_For_Subscribers(bool cancelled) {
        using var deadline = new CancellationTokenSource();
        var owned = new Mock<IAsyncDisposable>();
        var advisor = new Mock<IEventConsumeAdvisor>();
        var effective = default(CancellationToken);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
            .Returns((AdviceContext advice, EventContext _, CancellationToken token) => {
                advice.ServiceProvider.GetRequiredService<IAsyncDisposable>();
                effective = token;
                return Task.FromResult(AdviseResult.Continue);
            });
        var observed = new TaskCompletionSource<EventContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, CancellationToken>((context, _) => observed.TrySetResult(context))
                .Returns(Task.CompletedTask);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        var handledWith = default(CancellationToken);
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<CancellationToken>()))
               .Returns((SampleEvent _, CancellationToken token) => {
                   handledWith = token;
                   if (cancelled) deadline.Cancel();
                   token.ThrowIfCancellationRequested();
                   return Task.CompletedTask;
               });
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve("sample")).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(value => value.ListAsync(
            It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(SingleSubscription());
        // No CorrelationTracker is registered anywhere: a correlation id is event metadata, so the
        // delivery must reach subscription matching and the handlers instead of a reply path.
        await using var services = new ServiceCollection()
            .AddSingleton(registry.Object).AddSingleton(subscriptions.Object)
            .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
            .AddSingleton(handler.Object).AddSingleton(observer.Object).AddSingleton(advisor.Object)
            .AddScoped(_ => owned.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new EventExecutionCancellationShould.DeadlineRunner(
                    provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token))
            .BuildServiceProvider();
        using var host = new RabbitMqConsumerHost(services, null!, Options.Create(new RabbitMqEventOptions()),
            Options.Create(new System.Text.Json.JsonSerializerOptions()));
        var delivery = new RabbitMQ.Client.Events.BasicDeliverEventArgs("consumer", 1, false, "events", "sample",
            new BasicProperties { CorrelationId = "corr-1" },
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new SampleEvent()));

        var handling = InvokeHandleMessageAsync(host, delivery);
        if (cancelled) {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handling);
            Assert.Equal(deadline.Token, error.CancellationToken);
        } else {
            Assert.True(await handling);
        }
        var context = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("corr-1", context.CorrelationId);
        Assert.Equal(deadline.Token, effective);
        Assert.Equal(deadline.Token, handledWith);
        owned.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [Trait("Layer", "Integration")]
    public async Task Consume_Failures_Reach_Observers_In_Order_And_Nack_Once(bool advisorThrows, bool auditEnabled) {
        var failure = new InvalidOperationException("delivery failed");
        var firstObserverFailure = new InvalidOperationException("first observer failed");
        var secondObserverFailure = new InvalidOperationException("second observer failed");
        var order   = new List<string>();
        var observed = new TaskCompletionSource<EventContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .Returns(() => {
                   order.Add("advisor");
                   return advisorThrows ? Task.FromException<AdviseResult>(failure) : Task.FromResult(AdviseResult.Continue);
               });
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, CancellationToken>((context, _) => {
                    order.Add("observer");
                    observed.TrySetResult(context);
                }).Returns(Task.CompletedTask);
        observer.SetupGet(value => value.Order).Returns(3);
        var firstObserver = new Mock<IEventLifecycleObserver>();
        firstObserver.SetupGet(value => value.Order).Returns(1);
        firstObserver.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                     .Returns(() => {
                         order.Add("first");
                         return Task.FromException(firstObserverFailure);
                     });
        var secondObserver = new Mock<IEventLifecycleObserver>();
        secondObserver.SetupGet(value => value.Order).Returns(2);
        secondObserver.Setup(value => value.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                      .Returns(() => {
                          order.Add("second");
                          return Task.FromException(secondObserverFailure);
                      });
        var auditRow = new SchemataEvent { EventType = "sample", State = EventState.Recorded };
        SchemataEvent? persisted = null;
        var records = new Mock<IRepository<SchemataEvent>>();
        records.Setup(value => value.FirstOrDefaultAsync(
                   It.IsAny<Func<IQueryable<SchemataEvent>, IQueryable<SchemataEvent>>>(),
                   It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).ReturnsAsync(auditRow);
        records.Setup(value => value.UpdateAsync(It.IsAny<SchemataEvent>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
               .Callback((SchemataEvent updated, CancellationToken _, MutationOptions _) => {
                   persisted = updated;
                   order.Add("audit");
               }).ReturnsAsync(MutationResult.Applied);
        records.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<CancellationToken>()))
               .Returns(() => {
                   order.Add("handler");
                   return Task.FromException(failure);
               });
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve("sample")).Returns(typeof(SampleEvent));
        registry.Setup(value => value.GetRouting(typeof(SampleEvent))).Returns(EventRouting.Broadcast);
        var subscriptions = new Mock<IRepository<SchemataEventSubscription>>();
        subscriptions.Setup(value => value.ListAsync(
            It.IsAny<Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(SingleSubscription());
        var ready = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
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
        var connection = new Mock<IConnection>();
        connection.Setup(value => value.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(value => value.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));
        var registrations = new ServiceCollection();
        if (auditEnabled) {
            registrations.AddSingleton<IEventLifecycleObserver>(new SchemataEventAuditObserver(
                records.Object, Options.Create(new System.Text.Json.JsonSerializerOptions())));
        }
        await using var services = registrations.AddSingleton(observer.Object)
            .AddSingleton(secondObserver.Object).AddSingleton(firstObserver.Object)
            .AddSingleton<IEventConsumeAdvisor>(advisor.Object)
            .AddSingleton(registry.Object).AddSingleton(subscriptions.Object)
            .AddSingleton<IEventDispatchContext>(new EventDispatchContext())
            .AddSingleton(handler.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, ObservingScopeRunner>().BuildServiceProvider();
        using var host = new RabbitMqConsumerHost(services, connections.Object, Options.Create(new RabbitMqEventOptions()),
            Options.Create(new System.Text.Json.JsonSerializerOptions()));
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await consumer.HandleBasicDeliverAsync("consumer", 1, false, "events", "sample",
            new BasicProperties { CorrelationId = "corr-advisor" },
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new SampleEvent()), CancellationToken.None);

        var context = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Same(failure, context.Exception);
        var expected = new List<string> { "advisor" };
        if (!advisorThrows) expected.Add("handler");
        expected.AddRange(["first", "second", "observer"]);
        if (auditEnabled) {
            expected.Add("audit");
            Assert.Same(auditRow, persisted);
            Assert.Equal(EventState.Failed, persisted!.State);
            Assert.Equal("delivery failed", persisted.RecentError);
        }
        Assert.Equal(expected, order);
        var runner = Assert.IsType<ObservingScopeRunner>(services.GetRequiredService<IMessageExecutionScopeRunner>());
        var escaped = Assert.IsType<AggregateException>(runner.Failure);
        Assert.Equal(new[] { failure, firstObserverFailure, secondObserverFailure }, escaped.InnerExceptions);
        channel.Verify(value => value.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(value => value.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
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

    private static async Task<bool> InvokeHandleMessageAsync(
        RabbitMqConsumerHost                         host,
        RabbitMQ.Client.Events.BasicDeliverEventArgs delivery
    ) {
        var method = typeof(RabbitMqConsumerHost).GetMethod(
            "HandleMessageAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return await (Task<bool>)method!.Invoke(host, [Mock.Of<IChannel>(), delivery, CancellationToken.None])!;
    }

    private static async IAsyncEnumerable<SchemataEventSubscription> SingleSubscription() {
        yield return new SchemataEventSubscription { EventType = "sample" };
    }

    private static async IAsyncEnumerable<SchemataEventSubscription> EmptySubscriptions() {
        yield break;
    }

    public sealed class SampleEvent : IEvent;
}
