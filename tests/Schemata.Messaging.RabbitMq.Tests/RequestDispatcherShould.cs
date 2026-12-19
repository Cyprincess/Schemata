using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Messaging.RabbitMq.Runtime;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;
using Moq;
using Schemata.Messaging.Skeleton;

namespace Schemata.Messaging.RabbitMq.Tests;

/// <summary>
///     Asserts how <see cref="RabbitMqRequestDispatcher" /> restores replies: one flagged with
///     <see cref="RequestErrorHeaders.RemoteError" /> fails the awaiter with a
///     <see cref="RemoteRequestException" /> carrying only the stable reason, while a plain reply
///     completes it with the deserialized response. Invokes the private reply handler directly —
///     the exact entry point the reply consumer calls — so no broker connection is needed.
/// </summary>
public class RequestDispatcherShould
{
    [Fact]
    public async Task Reject_Lazy_Stream_Response_Before_Opening_A_Broker_Connection() {
        using var tracker     = new CorrelationTracker();
        var       connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        await using var transport = new RabbitMqRequestTransport(Options.Create(new RabbitMqRequestOptions()), connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);
        await Assert.ThrowsAsync<NotSupportedException>(() => dispatcher.SendAsync<LazyRequest, IAsyncEnumerable<string>>(new()));
        connections.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Preserve_InProcess_StreamDispatcher_When_RabbitMq_RequestDispatcher_Is_Registered() {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IRabbitMqConnectionProvider>());
        services.AddSingleton<CorrelationTracker>();
        services.AddSchemataStreams();
        services.AddRabbitMqRequestDispatcher(_ => { });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        Assert.IsType<InProcessStreamDispatcher>(scope.ServiceProvider.GetRequiredService<IStreamDispatcher>());
        Assert.IsType<RabbitMqRequestDispatcher>(scope.ServiceProvider.GetRequiredService<IRequestDispatcher>());
    }

    private sealed record LazyRequest : IRequest<IAsyncEnumerable<string>>;

    [Fact]
    public async Task ErrorHeaderedReply_FailsTheAwaiter_WithTheStableRemoteReason() {
        using var tracker         = new CorrelationTracker();
        await using var transport = CreateTransport(tracker);
        var tcs = new TaskCompletionSource<string>();
        var id  = tracker.Track(tcs, TimeSpan.FromMinutes(1));
        RegisterReplyType(transport, id, typeof(string));

        await DeliverAsync(transport, Reply(id, "{\"Reason\":\"cancelled\"}", new() { [RequestErrorHeaders.RemoteError] = true }));

        var failure = await Assert.ThrowsAsync<RemoteRequestException>(async () => await tcs.Task);
        Assert.Equal("cancelled", failure.Reason);
    }

    [Fact]
    public async Task ErrorHeaderedReply_AcceptsTheFlagDeliveredAsAString() {
        using var tracker         = new CorrelationTracker();
        await using var transport = CreateTransport(tracker);
        var tcs = new TaskCompletionSource<string>();
        var id  = tracker.Track(tcs, TimeSpan.FromMinutes(1));
        RegisterReplyType(transport, id, typeof(string));

        await DeliverAsync(transport, Reply(id, "{\"Reason\":\"internal\"}", new() { [RequestErrorHeaders.RemoteError] = "true" }));

        var failure = await Assert.ThrowsAsync<RemoteRequestException>(async () => await tcs.Task);
        Assert.Equal("internal", failure.Reason);
    }

    [Fact]
    public async Task PlainReply_CompletesTheAwaiter_WithTheDeserializedResponse() {
        using var tracker         = new CorrelationTracker();
        await using var transport = CreateTransport(tracker);
        var tcs = new TaskCompletionSource<string>();
        var id  = tracker.Track(tcs, TimeSpan.FromMinutes(1));
        RegisterReplyType(transport, id, typeof(string));

        await DeliverAsync(transport, Reply(id, "\"reply\""));

        Assert.Equal("reply", await tcs.Task);
    }

    [Theory]
    [InlineData(false, "{")]
    [InlineData(true, "{")]
    [InlineData(false, "{}")]
    [InlineData(true, "[]")]
    [Trait("Layer", "Unit")]
    public async Task MalformedReply_FailsTheAwaiter_WithTheDecodeError(bool remoteError, string payload) {
        using var tracker         = new CorrelationTracker();
        await using var transport = CreateTransport(tracker);
        var response = new TaskCompletionSource<string>();
        var id       = tracker.Track(response, TimeSpan.FromMinutes(1));
        RegisterReplyType(transport, id, typeof(string));

        await DeliverAsync(transport, Reply(id, payload, remoteError
            ? new() { [RequestErrorHeaders.RemoteError] = true }
            : null));

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () => await response.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(tracker.Abandon(id));
    }

    [Fact]
    public async Task PublishFailure_PropagatesTheError_AndReleasesReplyTracking() {
        using var tracker        = new CorrelationTracker();
        var       publishFailure = new InvalidOperationException("broker unreachable");
        BasicProperties? published = null;

        var publishChannel = CreatePublishChannel();
        publishChannel
            .Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                                            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                            It.IsAny<CancellationToken>()))
            .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                (_, _, _, props, _, _) => published = props)
            .Throws(publishFailure);

        await using var transport = CreateConnectedTransport(tracker, publishChannel.Object);
        var             dispatcher = new RabbitMqRequestDispatcher(transport, new ServiceCollection().BuildServiceProvider());

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Same(publishFailure, thrown);

        Assert.NotNull(published);
        var correlationId = published.CorrelationId!;
        Assert.False(ReplyTypes(transport).ContainsKey(correlationId));
        Assert.False(tracker.Abandon(correlationId));

        await DeliverAsync(transport, Reply(correlationId, "\"late\""));
        Assert.False(tracker.Abandon(correlationId));
    }

    [Fact]
    public async Task ReplyTimeout_FailsTheAwaiter_AndReleasesReplyTracking() {
        using var tracker = new CorrelationTracker();
        BasicProperties? published = null;

        var publishChannel = CreatePublishChannel();
        publishChannel
            .Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                                            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                            It.IsAny<CancellationToken>()))
            .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                (_, _, _, props, _, _) => published = props)
            .Returns(default(ValueTask));

        await using var transport = CreateConnectedTransport(tracker, publishChannel.Object, requestTimeoutMs: 50);
        var             dispatcher = new RabbitMqRequestDispatcher(transport, new ServiceCollection().BuildServiceProvider());

        await Assert.ThrowsAsync<TimeoutException>(() => dispatcher.SendAsync<PingRequest, string>(new()));

        var correlationId = published!.CorrelationId!;
        Assert.False(ReplyTypes(transport).ContainsKey(correlationId));
        Assert.False(tracker.Abandon(correlationId));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Failed_Declaration_Is_Attempted_On_The_Next_Send() {
        using var tracker = new CorrelationTracker();
        var failed = CreatePublishChannel();
        failed.Setup(c => c.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
              .ThrowsAsync(new InvalidOperationException("declaration failed"));
        var recovered = CreatePublishChannel();
        recovered.Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                 .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                     (_, _, _, props, _, _) => tracker.Complete(props.CorrelationId!, "recovered"))
                 .Returns(ValueTask.CompletedTask);
        await using var transport = CreateConnectedTransport(tracker, failed.Object, nextPublishChannel: recovered.Object);
        var dispatcher = new RabbitMqRequestDispatcher(transport);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal("recovered", await dispatcher.SendAsync<PingRequest, string>(new()));
        failed.Verify(c => c.DisposeAsync(), Times.Once);
        VerifyDeclaration(failed, Times.Once());
        VerifyDeclaration(recovered, Times.Once());
    }

    private static void VerifyDeclaration(Mock<IChannel> channel, Times times) {
        channel.Verify(c => c.ExchangeDeclareAsync("schemata.requests", "direct", true, It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), times);
    }

    private sealed record PingRequest : IRequest<string>;

    private static Mock<IChannel> CreatePublishChannel() {
        var channel = new Mock<IChannel>();
        channel
            .Setup(c => c.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                                               It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                                               It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return channel;
    }

    private static RabbitMqRequestTransport CreateConnectedTransport(
        CorrelationTracker tracker,
        IChannel           publishChannel,
        int                requestTimeoutMs = 30_000,
        IChannel?          nextPublishChannel = null) {
        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel
            .Setup(c => c.QueueDeclareAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                                            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                                            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel
            .Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
                                            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
                                            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("consumer-tag");

        var connection = new Mock<IConnection>();
        var channels = connection
            .SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(replyChannel.Object)
            .ReturnsAsync(publishChannel);
        if (nextPublishChannel is not null) channels.ReturnsAsync(nextPublishChannel);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions { RequestTimeoutMs = requestTimeoutMs }
                                        .Register<PingRequest, string>("ping"));

        return new(options, connections.Object, tracker);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Consecutive_Sends_Reuse_Shared_Reply_Queue_And_Pooled_Publish_Channel() {
        using var tracker = new CorrelationTracker();
        var replyTos      = new List<string>();

        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        var publishChannel = CreatePublishChannel();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.BasicPublishAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                          It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                      .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                          (_, _, _, props, _, _) => {
                              replyTos.Add(props.ReplyTo!);
                              tracker.Complete(props.CorrelationId!, $"reply-{replyTos.Count}");
                          })
                      .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions().Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        var first  = await dispatcher.SendAsync<PingRequest, string>(new());
        var second = await dispatcher.SendAsync<PingRequest, string>(new());

        Assert.Equal("reply-1", first);
        Assert.Equal("reply-2", second);
        VerifyDeclaration(publishChannel, Times.Once());
        Assert.Equal(2, replyTos.Count);
        Assert.Equal(replyTos[0], replyTos[1]);
        connections.Verify(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        replyChannel.Verify(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
        publishChannel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Lost_Reply_Consumer_Retires_Waiters_And_Only_Later_Sends_Recover(bool cancelled) {
        using var tracker = new CorrelationTracker();
        AsyncEventHandler<ShutdownEventArgs>? shutdownHandler = null;
        IAsyncBasicConsumer? consumer = null;
        var replyOpen1 = true;

        var replyChannel1 = new Mock<IChannel>();
        replyChannel1.SetupGet(c => c.IsOpen).Returns(() => replyOpen1);
        replyChannel1.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                     .Returns(Task.CompletedTask);
        replyChannel1.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        replyChannel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                     .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdownHandler = h);
        replyChannel1.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply-1", 0, 0));
        replyChannel1.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
                     .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                         (_, _, _, _, _, _, instance, _) => consumer = instance)
                     .ReturnsAsync("tag-1");

        var replyChannel2 = new Mock<IChannel>();
        replyChannel2.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel2.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply-2", 0, 0));
        replyChannel2.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag-2");

        var publishedCount = 0;
        var firstPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishChannel = CreatePublishChannel();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.BasicPublishAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                          It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                      .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                          (_, _, _, props, _, _) => {
                              var n = Interlocked.Increment(ref publishedCount);
                              if (n == 1) {
                                  firstPublished.TrySetResult();
                              } else {
                                  tracker.Complete(props.CorrelationId!, "recovered");
                              }
                          })
                      .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel1.Object)
                  .ReturnsAsync(publishChannel.Object)
                  .ReturnsAsync(replyChannel2.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions { RequestTimeoutMs = 30_000 }
                                        .Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        var inFlight = dispatcher.SendAsync<PingRequest, string>(new());
        await firstPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(shutdownHandler);

        if (cancelled) {
            Assert.NotNull(consumer);
            await consumer.HandleBasicConsumeOkAsync("tag-1", CancellationToken.None);
            await consumer.HandleBasicCancelAsync("tag-1", CancellationToken.None);
            var loss = await Assert.ThrowsAsync<InvalidOperationException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("outcome is unknown", loss.Message, StringComparison.Ordinal);
            Assert.True(replyChannel1.Object.IsOpen);
        } else {
            replyOpen1 = false;
            await shutdownHandler(replyChannel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(1, publishedCount);

        var recovered = await dispatcher.SendAsync<PingRequest, string>(new()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, publishedCount);
        Assert.Equal("recovered", recovered);
        replyChannel1.VerifyRemove(c => c.ChannelShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        replyChannel1.Verify(c => c.DisposeAsync(), Times.Once);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Recovered_Channel_Uses_A_New_Declaration_Generation() {
        using var tracker = new CorrelationTracker();

        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        AsyncEventHandler<ShutdownEventArgs>? shutdown = null;
        var publishChannel1 = CreatePublishChannel();
        publishChannel1.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                       .Callback<AsyncEventHandler<ShutdownEventArgs>>(handler => shutdown = handler);
        publishChannel1.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        publishChannel1.Setup(c => c.BasicPublishAsync(
                           It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                           It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                       .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                           (_, _, _, props, _, _) => tracker.Complete(props.CorrelationId!, "one"))
                       .Returns(ValueTask.CompletedTask);

        var publishChannel2 = CreatePublishChannel();
        publishChannel2.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel2.Setup(c => c.BasicPublishAsync(
                           It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                           It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                       .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                           (_, _, _, props, _, _) => tracker.Complete(props.CorrelationId!, "two"))
                       .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel1.Object)
                  .ReturnsAsync(publishChannel2.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions().Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        Assert.Equal("one", await dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.NotNull(shutdown);
        await shutdown(publishChannel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "connection lost"));
        Assert.Equal("two", await dispatcher.SendAsync<PingRequest, string>(new()));
        VerifyDeclaration(publishChannel1, Times.Once());
        VerifyDeclaration(publishChannel2, Times.Once());

        publishChannel1.Verify(c => c.DisposeAsync(), Times.Once);
        publishChannel2.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task MaxChannelPoolSize_Evicts_And_Disposes_Excess_Publish_Channels() {
        using var tracker = new CorrelationTracker();

        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        var firstInPublish  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishChannel1 = CreatePublishChannel();
        publishChannel1.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel1.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        publishChannel1.Setup(c => c.BasicPublishAsync(
                           It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                           It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                       .Returns(async (string _, string _, bool _, BasicProperties props, ReadOnlyMemory<byte> _, CancellationToken _) => {
                           firstInPublish.TrySetResult();
                           await releasePublish.Task;
                           tracker.Complete(props.CorrelationId!, "first");
                       });

        var publishChannel2 = CreatePublishChannel();
        publishChannel2.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel2.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        publishChannel2.Setup(c => c.BasicPublishAsync(
                           It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                           It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                       .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                           (_, _, _, props, _, _) => tracker.Complete(props.CorrelationId!, "second"))
                       .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel1.Object)
                  .ReturnsAsync(publishChannel2.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions { MaxChannelPoolSize = 1 }
                                        .Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        var send1 = dispatcher.SendAsync<PingRequest, string>(new());
        await firstInPublish.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var send2 = dispatcher.SendAsync<PingRequest, string>(new());
        Assert.Equal("second", await send2);
        releasePublish.SetResult();
        Assert.Equal("first", await send1);

        publishChannel1.Verify(c => c.DisposeAsync(), Times.Once);
        publishChannel2.Verify(c => c.DisposeAsync(), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Delayed_Previous_ReplySession_Shutdown_Does_Not_Cancel_Active_Session_Requests() {
        using var tracker = new CorrelationTracker();
        AsyncEventHandler<ShutdownEventArgs>? shutdown1 = null;
        var replyOpen1 = true;

        var replyChannel1 = new Mock<IChannel>();
        replyChannel1.SetupGet(c => c.IsOpen).Returns(() => replyOpen1);
        replyChannel1.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                     .Returns(Task.CompletedTask);
        replyChannel1.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        replyChannel1.SetupAdd(c => c.ChannelShutdownAsync += It.IsAny<AsyncEventHandler<ShutdownEventArgs>>())
                     .Callback<AsyncEventHandler<ShutdownEventArgs>>(h => shutdown1 = h);
        replyChannel1.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply-1", 0, 0));
        replyChannel1.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag-1");

        var replyChannel2 = new Mock<IChannel>();
        replyChannel2.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel2.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply-2", 0, 0));
        replyChannel2.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag-2");

        string? secondCorrelationId = null;
        var     secondPublished     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var     publishChannel      = CreatePublishChannel();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.BasicPublishAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                          It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                      .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                          (_, _, _, props, _, _) => {
                              if (secondCorrelationId is null && !replyOpen1) {
                                  secondCorrelationId = props.CorrelationId;
                                  secondPublished.TrySetResult();
                              } else {
                                  tracker.Complete(props.CorrelationId!, "first");
                              }
                          })
                      .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel1.Object)
                  .ReturnsAsync(publishChannel.Object)
                  .ReturnsAsync(replyChannel2.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions { RequestTimeoutMs = 30_000 }
                                        .Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        Assert.Equal("first", await dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.NotNull(shutdown1);

        replyOpen1 = false;
        var secondSend = dispatcher.SendAsync<PingRequest, string>(new());
        await secondPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await shutdown1!(replyChannel1.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "delayed close"));
        Assert.False(secondSend.IsCompleted);

        tracker.Complete(secondCorrelationId!, "still-alive");
        Assert.Equal("still-alive", await secondSend.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Closed_Reply_Channel_Before_Publish_Aborts_Without_Publishing() {
        using var tracker   = new CorrelationTracker();
        var       replyOpen = true;

        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(() => replyOpen);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        var publishChannel = new Mock<IChannel>();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        publishChannel.Setup(c => c.ExchangeDeclareAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                          It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                          It.IsAny<CancellationToken>()))
                      .Callback(() => replyOpen = false)
                      .Returns(Task.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions().Register<PingRequest, string>("ping"));
        await using var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var             dispatcher = new RabbitMqRequestDispatcher(transport);

        await Assert.ThrowsAsync<OperationCanceledException>(() => dispatcher.SendAsync<PingRequest, string>(new()));

        publishChannel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(ReplyTypes(transport));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Dispose_Cancels_Pending_Requests_And_Disposes_Pooled_Channels() {
        using var tracker = new CorrelationTracker();

        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);
        replyChannel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        var published      = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishChannel = CreatePublishChannel();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        publishChannel.Setup(c => c.BasicPublishAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                          It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                      .Callback(() => published.TrySetResult())
                      .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(connection.Object));

        var options = Options.Create(new RabbitMqRequestOptions { RequestTimeoutMs = 30_000 }
                                        .Register<PingRequest, string>("ping"));
        var transport  = new RabbitMqRequestTransport(options, connections.Object, tracker);
        var dispatcher = new RabbitMqRequestDispatcher(transport);

        var pending = dispatcher.SendAsync<PingRequest, string>(new());
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await transport.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        publishChannel.Verify(c => c.DisposeAsync(), Times.Once);
        replyChannel.Verify(c => c.DisposeAsync(), Times.Once);
    }

    private static ConcurrentDictionary<string, Type> ReplyTypes(RabbitMqRequestTransport transport) =>
        (ConcurrentDictionary<string, Type>)typeof(RabbitMqRequestTransport)
                                           .GetField("_replyTypes", BindingFlags.NonPublic | BindingFlags.Instance)!
                                           .GetValue(transport)!;

    private static RabbitMqRequestTransport CreateTransport(CorrelationTracker tracker) =>
        new(Options.Create(new RabbitMqRequestOptions()), null!, tracker);

    private static void RegisterReplyType(RabbitMqRequestTransport transport, string correlationId, Type responseType) {
        ReplyTypes(transport)[correlationId] = responseType;
    }

    private static async Task DeliverAsync(RabbitMqRequestTransport transport, BasicDeliverEventArgs ea) {
        var handle = (Task)typeof(RabbitMqRequestTransport)
                          .GetMethod("HandleReplyAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                          .Invoke(transport, [null, ea])!;
        await handle;
    }

    private static BasicDeliverEventArgs Reply(
        string                       correlationId,
        string                       body,
        Dictionary<string, object?>? headers = null
    ) {
        var props = new BasicProperties { CorrelationId = correlationId, ContentType = "application/json" };
        if (headers is not null) {
            props.Headers = headers;
        }

        return new("reply", 1, false, string.Empty, "reply.queue", props, Encoding.UTF8.GetBytes(body));
    }
}
