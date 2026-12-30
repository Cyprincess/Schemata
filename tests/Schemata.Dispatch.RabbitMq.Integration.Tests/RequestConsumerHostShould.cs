using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Abstractions.Advisors;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

public class RequestConsumerHostShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Reconnects_With_Backoff_After_Transient_Startup_Failure_And_Configures_Qos_And_Manual_Ack() {
        using var broker = new RequestConsumerChannel();
        var ready        = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acked        = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = RequestConsumerChannel.Create(ready);
        channel.Setup(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()))
               .Callback(() => acked.TrySetResult())
               .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var attempts    = 0;
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(() => {
                       var attempt = Interlocked.Increment(ref attempts);
                       if (attempt <= 2) {
                           return ValueTask.FromException<IConnection>(new InvalidOperationException("transient broker outage"));
                       }

                       return ValueTask.FromResult(connection.Object);
                   });

        var services = broker.AddConsumer(new ServiceCollection(), connections.Object, options => {
            ConfigureReconnect(options);
            options.PrefetchCount = 8;
        });
        services.AddRequestContract<Ping, string>("ping");
        services.AddScoped<IRequestHandler<Ping, string>, PingHandler>();
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.HandleBasicDeliverAsync(
            "tag", 42, false, "schemata.requests", "ping",
            new BasicProperties {
                ReplyTo       = RequestConsumerChannel.DefaultReplyTo,
                CorrelationId = "c-1",
                ContentType   = "application/octet-stream",
            },
            broker.ProtectRequest("ping", "c-1"), CancellationToken.None);

        await acked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        Assert.Equal(3, attempts);
        channel.Verify(c => c.BasicQosAsync(0, 8, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicConsumeAsync(
            "requests", false, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Handler_Failure_Publishes_Error_And_Nacks_Without_Requeue() {
        using var broker = new RequestConsumerChannel();
        var ready        = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nacked       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = RequestConsumerChannel.Create(ready);
        channel.Setup(c => c.BasicNackAsync(7, false, false, It.IsAny<CancellationToken>()))
               .Callback(() => nacked.TrySetResult())
               .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        var services = broker.AddConsumer(new ServiceCollection(), connections.Object, ConfigureReconnect);
        services.AddRequestContract<Ping, string>("ping");
        services.AddScoped<IRequestHandler<Ping, string>, ThrowingPingHandler>();
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.HandleBasicDeliverAsync(
            "tag", 7, false, "schemata.requests", "ping",
            new BasicProperties {
                ReplyTo       = RequestConsumerChannel.DefaultReplyTo,
                CorrelationId = "c-2",
                ContentType   = "application/octet-stream",
            },
            broker.ProtectRequest("ping", "c-2"), CancellationToken.None);

        await nacked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        channel.Verify(c => c.BasicPublishAsync(
            string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicNackAsync(7, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Layer", "Integration")]
    public async Task Closed_Or_Cancelled_Request_Consumer_Reconnects_Only_When_Running(bool cancelled, bool stopping) {
        using var broker = new RequestConsumerChannel();
        var ready1       = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2       = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncEventHandler<ShutdownEventArgs>? shutdown1 = null;

        var channel1 = RequestConsumerChannel.Create(ready1);
        channel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdown1 = h);

        var channel2 = RequestConsumerChannel.Create(ready2);

        var connection = new Mock<IConnection>();
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel1.Object)
                  .ReturnsAsync(channel2.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        var handled = 0;
        var services = broker.AddConsumer(new ServiceCollection(), connections.Object, ConfigureReconnect);
        services.AddRequestContract<Ping, string>("ping");
        services.AddScoped<IRequestHandler<Ping, string>>(_ => new PingHandler(() => Interlocked.Increment(ref handled)));
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(shutdown1);

        if (cancelled) {
            await consumer.HandleBasicConsumeOkAsync("consumer-tag", CancellationToken.None);
        }

        if (stopping) {
            var shutdown = host.StopAsync(CancellationToken.None);
            await consumer.HandleBasicCancelAsync("consumer-tag", CancellationToken.None);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        } else {
            if (cancelled) {
                await consumer.HandleBasicCancelAsync("consumer-tag", CancellationToken.None);
            } else {
                await shutdown1(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "channel closed"));
            }

            var replacement = await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Deliver(consumer, "retired", 11).WaitAsync(TimeSpan.FromSeconds(5));
            await Deliver(replacement, "current", 12).WaitAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(stopping ? 0 : 1, handled);
        channel1.Verify(c => c.BasicAckAsync(11, false, It.IsAny<CancellationToken>()), Times.Never);
        channel2.Verify(c => c.BasicAckAsync(12, false, It.IsAny<CancellationToken>()),
            Times.Exactly(stopping ? 0 : 1));
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(stopping ? 1 : 2));

        channel1.VerifyRemove(c => c.ChannelShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        connection.VerifyRemove(c => c.ConnectionShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.AtLeastOnce);
        channel1.Verify(c => c.DisposeAsync(), Times.Once);
        channel2.Verify(c => c.DisposeAsync(), Times.Exactly(stopping ? 0 : 1));

        Task Deliver(IAsyncBasicConsumer receiver, string correlation, ulong tag) =>
            receiver.HandleBasicDeliverAsync("consumer-tag", tag, false, "schemata.requests", "ping",
                new BasicProperties {
                    ReplyTo = RequestConsumerChannel.DefaultReplyTo,
                    CorrelationId = correlation,
                    ContentType = "application/octet-stream",
                }, broker.ProtectRequest("ping", correlation), CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Blocked_Old_Generation_Handler_Does_Not_Publish_Or_Ack_On_Reconnected_Channel(bool cancelStop) {
        using var broker = new RequestConsumerChannel();
        var ready1 = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2 = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new DeliveryGates();
        var current = new DeliveryGates();
        var ch1Disposed = Signal();
        var ch2Disposed = Signal();
        AsyncEventHandler<ShutdownEventArgs>? shutdown1 = null;

        var channel1 = RequestConsumerChannel.Create(ready1);
        channel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdown1 = h);
        channel1.Setup(c => c.DisposeAsync()).Callback(() => ch1Disposed.TrySetResult()).Returns(ValueTask.CompletedTask);
        var channel2 = RequestConsumerChannel.Create(ready2);
        channel2.Setup(c => c.DisposeAsync()).Callback(() => ch2Disposed.TrySetResult()).Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel1.Object)
                  .ReturnsAsync(channel2.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);

        var services = broker.AddConsumer(new ServiceCollection(), connections.Object, ConfigureReconnect);
        services.AddRequestContract<Ping, string>("ping");
        services.AddScoped<IRequestHandler<Ping, string>>(_ => new BlockingPingHandler(old, current));
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();
        var guard = TimeSpan.FromSeconds(5);

        await host.StartAsync(CancellationToken.None);
        try {
            var consumer1 = await ready1.Task.WaitAsync(guard);
            var oldDelivery = DeliverAsync(consumer1, 99, "c-old");
            await old.Entered.Task.WaitAsync(guard);

            await shutdown1!(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
            var consumer2 = await ready2.Task.WaitAsync(guard);
            var newDelivery = DeliverAsync(consumer2, 100, "c-new");
            await current.Entered.Task.WaitAsync(guard);

            if (cancelStop) {
                using var budget = new CancellationTokenSource();
                var stopped = host.StopAsync(budget.Token);
                budget.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(guard));
            }

            var stopping = host.StopAsync(CancellationToken.None);
            old.ReleaseHandler.TrySetResult();
            current.ReleaseHandler.TrySetResult();
            await Task.WhenAll(old.Disposing.Task, current.Disposing.Task).WaitAsync(guard);
            Assert.False(stopping.IsCompleted);
            Assert.False(ch1Disposed.Task.IsCompleted);
            Assert.False(ch2Disposed.Task.IsCompleted);

            var first = cancelStop ? old : current;
            var firstDisposed = cancelStop ? ch1Disposed : ch2Disposed;
            var lastDisposed = cancelStop ? ch2Disposed : ch1Disposed;
            first.ReleaseScope.TrySetResult();
            await firstDisposed.Task.WaitAsync(guard);
            Assert.False(stopping.IsCompleted);
            Assert.False(lastDisposed.Task.IsCompleted);

            old.ReleaseScope.TrySetResult();
            current.ReleaseScope.TrySetResult();
            await Task.WhenAll(oldDelivery, newDelivery, ch1Disposed.Task, ch2Disposed.Task, stopping).WaitAsync(guard);
        } finally {
            old.ReleaseHandler.TrySetResult();
            current.ReleaseHandler.TrySetResult();
            old.ReleaseScope.TrySetResult();
            current.ReleaseScope.TrySetResult();
            await host.StopAsync(CancellationToken.None).WaitAsync(guard);
        }

        foreach (var channel in new[] { channel1, channel2 }) {
            channel.Verify(c => c.BasicPublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
            channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            channel.Verify(c => c.DisposeAsync(), Times.Once);
        }

        Task DeliverAsync(IAsyncBasicConsumer consumer, ulong tag, string correlation) =>
            consumer.HandleBasicDeliverAsync(
                "tag", tag, false, "schemata.requests", "ping",
                new BasicProperties {
                    ReplyTo       = RequestConsumerChannel.DefaultReplyTo,
                    CorrelationId = correlation,
                    ContentType   = "application/octet-stream",
                },
                broker.ProtectRequest("ping", correlation, body: JsonSerializer.SerializeToElement(new { id = correlation })),
                CancellationToken.None);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void ConfigureReconnect(RabbitMqRequestOptions options) {
        options.ReconnectInitialDelayMs = 5;
        options.ReconnectMaxDelayMs     = 20;
    }

    private sealed record Ping(string? Id = null) : IRequest<string>;

    private sealed class PingHandler(Action onHandle) : IRequestHandler<Ping, string>
    {
        public PingHandler() : this(static () => { }) { }

        public Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default) {
            onHandle();
            return Task.FromResult("pong");
        }
    }

    private sealed class ThrowingPingHandler : IRequestHandler<Ping, string>
    {
        public Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default)
            => throw new InvalidOperationException("boom");
    }

    private sealed class DeliveryGates
    {
        public TaskCompletionSource Entered { get; } = Signal();
        public TaskCompletionSource ReleaseHandler { get; } = Signal();
        public TaskCompletionSource Disposing { get; } = Signal();
        public TaskCompletionSource ReleaseScope { get; } = Signal();
    }

    private sealed class BlockingPingHandler(DeliveryGates old, DeliveryGates current) : IRequestHandler<Ping, string>, IAsyncDisposable
    {
        private DeliveryGates? _delivery;

        public async Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default) {
            var delivery = request.Id switch {
                "c-old" => old,
                "c-new" => current,
                _       => throw new InvalidOperationException("Unexpected delivery."),
            };
            _delivery = delivery;
            delivery.Entered.TrySetResult();
            await delivery.ReleaseHandler.Task;
            return "late-pong";
        }

        public async ValueTask DisposeAsync() {
            if (_delivery is { } delivery) {
                delivery.Disposing.TrySetResult();
                await delivery.ReleaseScope.Task;
            }
        }
    }
}
