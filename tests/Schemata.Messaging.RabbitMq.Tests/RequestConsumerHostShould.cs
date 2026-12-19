using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Messaging.RabbitMq.Runtime;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Messaging.RabbitMq.Tests;

public class RequestConsumerHostShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Reconnects_With_Backoff_After_Transient_Startup_Failure_And_Configures_Qos_And_Manual_Ack() {
        var ready = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = CreateChannelMock(ready);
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

        var services = new ServiceCollection();
        services.AddScoped<InProcessRequestDispatcher>();
        services.AddScoped<IRequestHandler<Ping, string>, PingHandler>();
        await using var provider = services.BuildServiceProvider();

        var options = Options.Create(new RabbitMqRequestOptions {
            QueueName               = "requests",
            PrefetchCount           = 8,
            ReconnectInitialDelayMs = 5,
            ReconnectMaxDelayMs     = 20,
        }.Register<Ping, string>("ping"));

        using var host = new RabbitMqRequestConsumerHost(
            options,
            connections.Object,
            new MessageExecutionScopeRunner(new MessageExecutionScopeFactory(provider.GetRequiredService<IServiceScopeFactory>())));

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.HandleBasicDeliverAsync(
            "tag", 42, false, "schemata.requests", "ping",
            new BasicProperties { ReplyTo = "reply.queue", CorrelationId = "c-1" },
            Encoding.UTF8.GetBytes("{}"), CancellationToken.None);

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
    [Trait("Layer", "Unit")]
    public async Task Handler_Failure_Publishes_Error_And_Nacks_Without_Requeue() {
        var ready  = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nacked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var channel = CreateChannelMock(ready);
        channel.Setup(c => c.BasicNackAsync(7, false, false, It.IsAny<CancellationToken>()))
               .Callback(() => nacked.TrySetResult())
               .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        var services = new ServiceCollection();
        services.AddScoped<InProcessRequestDispatcher>();
        services.AddScoped<IRequestHandler<Ping, string>, ThrowingPingHandler>();
        await using var provider = services.BuildServiceProvider();

        var options = Options.Create(new RabbitMqRequestOptions {
            QueueName               = "requests",
            ReconnectInitialDelayMs = 5,
            ReconnectMaxDelayMs     = 20,
        }.Register<Ping, string>("ping"));

        using var host = new RabbitMqRequestConsumerHost(
            options,
            connections.Object,
            new MessageExecutionScopeRunner(new MessageExecutionScopeFactory(provider.GetRequiredService<IServiceScopeFactory>())));

        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.HandleBasicDeliverAsync(
            "tag", 7, false, "schemata.requests", "ping",
            new BasicProperties { ReplyTo = "reply.queue", CorrelationId = "c-2" },
            Encoding.UTF8.GetBytes("{}"), CancellationToken.None);

        await nacked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync(CancellationToken.None);

        channel.Verify(c => c.BasicPublishAsync(
            string.Empty, "reply.queue", true, It.IsAny<BasicProperties>(),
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

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        using var provider = new ServiceCollection().BuildServiceProvider();
        var options = Options.Create(new RabbitMqRequestOptions {
            QueueName               = "requests",
            ReconnectInitialDelayMs = 5,
            ReconnectMaxDelayMs     = 20,
        });

        using var host = new RabbitMqRequestConsumerHost(
            options,
            connections.Object,
            new MessageExecutionScopeRunner(new MessageExecutionScopeFactory(provider.GetRequiredService<IServiceScopeFactory>())));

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
                Assert.True(channel1.Object.IsOpen);
            } else {
                await shutdown1(channel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "channel closed"));
            }

            await ready2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync(CancellationToken.None);
        }

        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(stopping ? 1 : 2));

        channel1.VerifyRemove(c => c.ChannelShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        connection.VerifyRemove(c => c.ConnectionShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.AtLeastOnce);
        channel1.Verify(c => c.DisposeAsync(), Times.Once);
        channel2.Verify(c => c.DisposeAsync(), Times.Exactly(stopping ? 0 : 1));
    }

    private static Mock<IChannel> CreateChannelMock(TaskCompletionSource<IAsyncBasicConsumer> ready) {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.QueueDeclareAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("requests", 0, 0));
        channel.Setup(c => c.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicQosAsync(It.IsAny<uint>(), It.IsAny<ushort>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>())).Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (_, _, _, _, _, _, consumer, _) => ready.TrySetResult(consumer))
               .ReturnsAsync("consumer-tag");
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel;
    }

    private sealed record Ping : IRequest<string>;

    private sealed class PingHandler : IRequestHandler<Ping, string>
    {
        public Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default)
            => Task.FromResult("pong");
    }

    private sealed class ThrowingPingHandler : IRequestHandler<Ping, string>
    {
        public Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default)
            => throw new InvalidOperationException("boom");
    }
}
