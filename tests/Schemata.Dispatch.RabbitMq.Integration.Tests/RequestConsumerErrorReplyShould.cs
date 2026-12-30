using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch.RabbitMq.Runtime;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

public class RequestConsumerErrorReplyShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Domain_Failure_Publishes_Protected_Domain_Error_And_Acks_Once() {
        BasicProperties? properties = null;
        byte[]?          bodyBytes  = null;
        using var broker = new RequestConsumerChannel();
        broker.Channel.Setup(c => c.BasicPublishAsync(
                   string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                  (_, _, _, p, body, _) => {
                      properties = p;
                      bodyBytes  = body.ToArray();
                  })
              .Returns(ValueTask.CompletedTask);

        await using var provider = BuildProvider(broker, new PermissionDeniedException());
        var host = provider.GetRequiredService<IHostedService>();

        await broker.DeliverAsync(host);

        Assert.NotNull(properties);
        Assert.Equal("corr-42", properties.CorrelationId);
        Assert.Equal("application/octet-stream", properties.ContentType);
        Assert.NotNull(bodyBytes);

        var reply = broker.Protection.OpenReply(bodyBytes, "ping", "corr-42");
        Assert.Null(reply.Body);
        Assert.NotNull(reply.Error);
        Assert.Equal(RequestFailureKinds.Domain, reply.Error.Kind);
        Assert.Equal(403, reply.Error.Code);

        broker.Channel.Verify(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()), Times.Once);
        broker.Channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, RequestFailureKinds.Cancelled)]
    [InlineData(false, RequestFailureKinds.Internal)]
    [Trait("Layer", "Integration")]
    public async Task NonDomain_Handler_Failure_Publishes_Protected_Safe_Reason_And_Nacks_Without_Leaking_Text(bool cancelled, string expectedKind) {
        byte[]? bodyBytes = null;
        using var broker  = new RequestConsumerChannel();
        broker.Channel.Setup(c => c.BasicPublishAsync(
                   string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                  (_, _, _, _, body, _) => bodyBytes = body.ToArray())
              .Returns(ValueTask.CompletedTask);

        Exception failure = cancelled
            ? new OperationCanceledException("secret-cancel-reason")
            : new InvalidOperationException("secret-db-password");
        await using var provider = BuildProvider(broker, failure);
        var host = provider.GetRequiredService<IHostedService>();

        await broker.DeliverAsync(host);

        Assert.NotNull(bodyBytes);
        var reply = broker.Protection.OpenReply(bodyBytes, "ping", "corr-42");
        Assert.Null(reply.Body);
        Assert.NotNull(reply.Error);
        Assert.Equal(expectedKind, reply.Error.Kind);
        Assert.DoesNotContain("secret", reply.Error.Details.GetRawText(), StringComparison.OrdinalIgnoreCase);
        AssertNack(broker);
    }

    [Theory]
    [InlineData("reply.legacy", "application/octet-stream", false)]
    [InlineData("amq.rabbitmq.reply-to.", "application/octet-stream", false)]
    [InlineData(RequestConsumerChannel.DefaultReplyTo, "application/json", false)]
    [InlineData(RequestConsumerChannel.DefaultReplyTo, "application/octet-stream", true)]
    [Trait("Layer", "Integration")]
    public async Task Invalid_Inbound_Frame_Nacks_Without_Executing_Handler_Or_Publishing_Reply(
        string replyTo,
        string contentType,
        bool   corruptCiphertext
    ) {
        var executed     = 0;
        using var broker = new RequestConsumerChannel();
        var services = broker.AddConsumer(new ServiceCollection());
        services.AddRequestContract<Ping, Unit>("ping");
        services.AddScoped<IRequestHandler<Ping, Unit>>(_ => new CountingPingHandler(() => Interlocked.Increment(ref executed)));
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        byte[]? overrideBody = corruptCiphertext ? Encoding.UTF8.GetBytes("{\"legacy\":true}") : null;
        await broker.DeliverAsync(host, replyTo: replyTo, contentType: contentType, bodyOverride: overrideBody);

        Assert.Equal(0, executed);
        broker.Channel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
        AssertNack(broker);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Reply_Publish_Failure_After_Business_Execution_Does_Not_Retry_Handler_Or_Send_Second_Reply() {
        var executed     = 0;
        using var broker = new RequestConsumerChannel();
        broker.Channel.Setup(c => c.BasicPublishAsync(
            string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Throws(new InvalidOperationException("channel-secret-reply-text"));

        var loggedMessages = new List<string>();
        var logger         = new Mock<ILogger>();
        logger.Setup(l => l.Log(
            It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
              .Callback<LogLevel, EventId, object, Exception?, Delegate>((_, _, state, ex, _) => {
                  Assert.Null(ex); // Raw unscreened exceptions must not be logged.
                  loggedMessages.Add(state.ToString() ?? string.Empty);
              });
        var logging = new Mock<ILoggerFactory>();
        logging.Setup(factory => factory.CreateLogger(It.IsAny<string>())).Returns(logger.Object);

        var services = broker.AddConsumer(new ServiceCollection());
        services.AddSingleton<ILogger<RabbitMqRequestConsumerHost>>(new Logger<RabbitMqRequestConsumerHost>(logging.Object));
        services.AddRequestContract<Ping, Unit>("ping");
        services.AddScoped<IRequestHandler<Ping, Unit>>(_ => new CountingPingHandler(() => Interlocked.Increment(ref executed)));
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        await broker.DeliverAsync(host);

        Assert.Equal(1, executed);
        broker.Channel.Verify(c => c.BasicPublishAsync(
            string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.DoesNotContain(loggedMessages, m => m.Contains("channel-secret-reply-text", StringComparison.Ordinal));
        AssertNack(broker);
    }

    private static void AssertNack(RequestConsumerChannel broker) {
        broker.Channel.Verify(c => c.BasicNackAsync(42, false, false, It.IsAny<CancellationToken>()), Times.Once);
        broker.Channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ServiceProvider BuildProvider(RequestConsumerChannel broker, Exception failure) {
        var services = broker.AddConsumer(new ServiceCollection());
        services.AddRequestContract<Ping, Unit>("ping");
        services.AddScoped<IRequestHandler<Ping, Unit>>(_ => new ExplodingPingHandler(failure));
        return services.BuildServiceProvider();
    }

    private sealed record Ping : ICommand;

    private sealed class ExplodingPingHandler(Exception failure) : IRequestHandler<Ping, Unit>
    {
        public Task<Unit> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default) => throw failure;
    }

    private sealed class CountingPingHandler(Action onRun) : IRequestHandler<Ping, Unit>
    {
        public Task<Unit> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default) {
            onRun();
            return Task.FromResult(Unit.Value);
        }
    }
}
