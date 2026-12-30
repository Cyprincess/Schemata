using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public class RequestDispatcherShould
{
    [Fact]
    public async Task Reject_Lazy_Stream_Response_Before_Opening_A_Broker_Connection() {
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var services    = new ServiceCollection();
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "svc");

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher           = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            dispatcher.SendAsync<LazyRequest, IAsyncEnumerable<string>>(new()));
        connections.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Enumerate_Local_Stream_Without_Publishing_Broker_Frames() {
        using var broker = new Fixtures.BrokerPair();
        var services = new ServiceCollection();
        services.AddSchemataStreams();
        broker.ConfigureClient(services);
        services.AddScoped<IStreamRequestHandler<ProbeStream, string>, ProbeStreamHandler>();

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IStreamDispatcher>();
        using var deadline = new CancellationTokenSource(Fixtures.BrokerPair.Timeout);
        var items = new List<string>();
        await foreach (var item in dispatcher.Stream<ProbeStream, string>(new("value"), ct: deadline.Token)) {
            items.Add(item);
        }

        Assert.Equal(["value:first", "value:last"], items);
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Decode_Trusted_Replies_Domain_Errors_Remote_Failures_And_Malformed_Business_Results() {
        using var broker = new RequestConsumerChannel();
        IAsyncBasicConsumer? consumer = null;
        var mode = "ok";
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        broker.Channel.Setup(c => c.BasicConsumeAsync(
            "amq.rabbitmq.reply-to", true, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
              .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                  (_, _, _, _, _, _, instance, _) => consumer = instance)
              .ReturnsAsync("direct-tag");

        broker.Channel.Setup(c => c.BasicPublishAsync(
            "schemata.requests", "ping", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Returns(async (string _, string rk, bool _, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                  var req = broker.Protection.OpenRequest(body.ToArray(), rk, props.CorrelationId!);
                  ReplyEnvelope reply = mode switch {
                      "ok" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          new ReplyValue(JsonSerializer.SerializeToElement("pong")), null),
                      "domain" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, PublicRequestFailure.Encode(new NotFoundException())),
                      "cancelled" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, DefaultRequestFailureCodec.CancelledFailure),
                      "internal" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, DefaultRequestFailureCodec.InternalFailure),
                      "unknown-kind" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, new RequestFailure("unrecognized", 500, "UNKNOWN", JsonSerializer.SerializeToElement(new { }))),
                      "unknown-domain" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, new RequestFailure(RequestFailureKinds.Domain, 400, "INVALID_ARGUMENT",
                              JsonSerializer.SerializeToElement(new { Type = "unrecognized" }))),
                      "invalid-transition" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, new RequestFailure(RequestFailureKinds.Domain, 201, "FAILED_PRECONDITION",
                              JsonSerializer.SerializeToElement(new { Type = "failed_precondition" }))),
                      "negative-retry" or "unrepresentable-retry" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          null, new RequestFailure(RequestFailureKinds.Domain, 429, "RESOURCE_EXHAUSTED",
                              JsonSerializer.SerializeToElement(new {
                                  Type = "quota_exceeded",
                                  RetryDelayTicks = mode == "negative-retry" ? -1L : 315_576_000_000L * TimeSpan.TicksPerSecond + 1,
                              }))),
                      "malformed-body" => new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                          new ReplyValue(JsonSerializer.SerializeToElement(new { wrong = 123 })), null),
                      _ => throw new InvalidOperationException(),
                  };

                  await consumer!.HandleBasicDeliverAsync(
                      "direct-tag", 1, false, string.Empty, "amq.rabbitmq.reply-to",
                      new BasicProperties { CorrelationId = req.CorrelationId, ContentType = "application/octet-stream" },
                      broker.Protection.ProtectReply(reply), ct);

                  if (mode == "ok") await first.Task;
              });

        var services = new ServiceCollection();
        services.AddSingleton(broker.ProtectionProvider);
        services.AddSingleton(broker.Connections);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = RequestConsumerChannel.DefaultServiceName);
        services.AddRequestContract<PingRequest, string>("ping");

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher           = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        try {
            Assert.Equal("pong", await dispatcher.SendAsync<PingRequest, string>(new()).WaitAsync(Fixtures.BrokerPair.Timeout));
        } finally {
            first.SetResult();
        }

        mode = "domain";
        var notFound = await Assert.ThrowsAsync<NotFoundException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(404, notFound.Code);

        mode = "cancelled";
        var cancelled = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(DispatchOutcome.Unknown, cancelled.Outcome);

        mode = "internal";
        var internalErr = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(DispatchOutcome.Unknown, internalErr.Outcome);

        mode = "unknown-kind";
        var unrecognized = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(DispatchOutcome.Unknown, unrecognized.Outcome);

        foreach (var invalidMode in new[] { "unknown-domain", "invalid-transition", "negative-retry", "unrepresentable-retry" }) {
            mode = invalidMode;
            var failure = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
            Assert.Equal(DispatchOutcome.Unknown, failure.Outcome);
        }

        mode = "malformed-body";
        var malformed = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(DispatchOutcome.Unknown, malformed.Outcome);
    }

    [Fact]
    public async Task Reuse_Single_Direct_Reply_Channel_Across_Consecutive_Sends_And_Recover_After_Declaration_Failure() {
        using var broker = new RequestConsumerChannel();
        var failedChannelDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedCh = new Mock<IChannel>();
        failedCh.SetupGet(c => c.IsOpen).Returns(true);
        failedCh.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("declare-failed"));
        failedCh.Setup(c => c.DisposeAsync())
                .Callback(() => failedChannelDisposed.TrySetResult())
                .Returns(ValueTask.CompletedTask);

        IAsyncBasicConsumer? consumer = null;
        var replyCount = 0;
        var okCh       = new Mock<IChannel>();
        okCh.SetupGet(c => c.IsOpen).Returns(true);
        okCh.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        okCh.Setup(c => c.BasicConsumeAsync(
            "amq.rabbitmq.reply-to", true, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                (_, _, _, _, _, _, instance, _) => consumer = instance)
            .ReturnsAsync("direct-tag");
        okCh.Setup(c => c.BasicPublishAsync(
            "schemata.requests", "ping", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string rk, bool _, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                var req   = broker.Protection.OpenRequest(body.ToArray(), rk, props.CorrelationId!);
                var n     = Interlocked.Increment(ref replyCount);
                var reply = new ReplyEnvelope(req.Contract, req.CorrelationId, req.Deadline,
                    new ReplyValue(JsonSerializer.SerializeToElement($"reply-{n}")), null);
                await consumer!.HandleBasicDeliverAsync(
                    "direct-tag", (ulong)n, false, string.Empty, "amq.rabbitmq.reply-to",
                    new BasicProperties { CorrelationId = req.CorrelationId, ContentType = "application/octet-stream" },
                    broker.Protection.ProtectReply(reply), ct);
            });
        okCh.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(failedCh.Object)
                  .ReturnsAsync(okCh.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);

        var services = new ServiceCollection();
        services.AddSingleton(broker.ProtectionProvider);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = RequestConsumerChannel.DefaultServiceName);
        services.AddRequestContract<PingRequest, string>("ping");

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher           = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var err = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal(DispatchOutcome.NotSent, err.Outcome);
        await failedChannelDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        failedCh.Verify(c => c.DisposeAsync(), Times.Once);

        Assert.Equal("reply-1", await dispatcher.SendAsync<PingRequest, string>(new()));
        Assert.Equal("reply-2", await dispatcher.SendAsync<PingRequest, string>(new()));
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        okCh.Verify(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed record LazyRequest : IRequest<IAsyncEnumerable<string>>;

    private sealed record PingRequest : IRequest<string>;

    private sealed record ProbeStream(string Value) : IStreamRequest<string>;

    private sealed class ProbeStreamHandler : IStreamRequestHandler<ProbeStream, string>
    {
        public async IAsyncEnumerable<string> HandleAsync(
            ProbeStream request, StreamExecutionContext context, [EnumeratorCancellation] CancellationToken ct = default
        ) {
            yield return request.Value + ":first";
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return request.Value + ":last";
        }
    }
}
