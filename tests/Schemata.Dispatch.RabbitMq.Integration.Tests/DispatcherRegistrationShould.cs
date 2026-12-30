using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

public class DispatcherRegistrationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Reject_Unregistered_Request_Regardless_Of_Registration_Order(bool dispatchFirst) {
        var handler     = new PriceHandler();
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var services    = new ServiceCollection();
        services.AddSingleton<IRequestHandler<PriceQuery, decimal>>(handler);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        if (dispatchFirst) {
            services.AddDispatch();
        }

        services.AddRabbitMqRequestDispatcher(_ => { });
        services.AddDispatch();
        services.AddDispatch();

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher           = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.SendAsync<PriceQuery, decimal>(new("widget")));

        Assert.Contains(nameof(PriceQuery), error.Message);
        Assert.Equal(0, handler.Calls);
        connections.Verify(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Layer", "Integration")]
    public async Task Reject_Conflicting_Contracts_Before_Contacting_The_Broker(bool sameName) {
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var services    = new ServiceCollection();
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(_ => { });
        services.AddRequestContract<PriceQuery, decimal>("pricing.quote");
        if (sameName) {
            services.AddRequestContract<ProbeRequest, string>("pricing.quote");
        } else {
            services.AddRequestContract<PriceQuery, decimal>("pricing.other");
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await dispatcher.SendAsync<PriceQuery, decimal>(new("widget"));
        });

        Assert.Contains(sameName ? "pricing.quote" : nameof(PriceQuery), error.Message);
        connections.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Propagate_Caller_Scoped_Context_Inside_Protected_Envelope_On_Single_Direct_Reply_Channel() {
        using var broker = new RequestConsumerChannel();
        IAsyncBasicConsumer? directConsumer = null;

        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(
            "amq.rabbitmq.reply-to", true, It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (_, _, _, _, _, _, consumer, _) => directConsumer = consumer)
               .ReturnsAsync("direct-tag");
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        var services = new ServiceCollection();
        services.AddSingleton(broker.ProtectionProvider);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = RequestConsumerChannel.DefaultServiceName);
        services.AddRequestContract<ProbeRequest, string>("probe");
        services.AddScoped<ScopedContextDependency>();
        services.AddSingleton<IMessageContextPropagator, ScopedPropagator>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions {
            ValidateScopes  = true,
            ValidateOnBuild = true,
        });

        var capturedScopes = new List<string?>();
        var replyTos       = new List<string>();
        channel.Setup(c => c.BasicPublishAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                    It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns(async (string _, string rk, bool _, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                   // Context MUST NOT appear in plaintext AMQP headers.
                   Assert.True(props.Headers is null || !props.Headers.ContainsKey(MessageContextHeaders.Prefix + "probe"));
                   var opened = broker.Protection.OpenRequest(body.ToArray(), rk, props.CorrelationId!);
                   capturedScopes.Add(opened.Context?.Items["probe"]);
                   replyTos.Add(props.ReplyTo!);

                   var reply = new ReplyEnvelope(
                       opened.Contract,
                       opened.CorrelationId,
                       opened.Deadline,
                       new ReplyValue(JsonSerializer.SerializeToElement("ok")),
                       null);
                   await directConsumer!.HandleBasicDeliverAsync(
                       "direct-tag", 1, false, string.Empty, "amq.rabbitmq.reply-to",
                       new BasicProperties { CorrelationId = opened.CorrelationId, ContentType = "application/octet-stream" },
                       broker.Protection.ProtectReply(reply), ct);
               });

        await using var scopeA = provider.CreateAsyncScope();
        await using var scopeB = provider.CreateAsyncScope();

        scopeA.ServiceProvider.GetRequiredService<ScopedContextDependency>().Value = "tenant-a";
        scopeB.ServiceProvider.GetRequiredService<ScopedContextDependency>().Value = "tenant-b";

        var fromA = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var fromB = scopeB.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.NotSame(fromA, fromB);

        Assert.Equal("ok", await fromA.SendAsync<ProbeRequest, string>(new()));
        Assert.Equal("ok", await fromB.SendAsync<ProbeRequest, string>(new()));

        Assert.Equal(["tenant-a", "tenant-b"], capturedScopes);
        Assert.Equal(["amq.rabbitmq.reply-to", "amq.rabbitmq.reply-to"], replyTos);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed record PriceQuery(string Product) : IRequest<decimal>;

    private sealed class PriceHandler : IRequestHandler<PriceQuery, decimal>
    {
        public int Calls { get; private set; }

        public Task<decimal> HandleAsync(PriceQuery request, AdviceContext context, CancellationToken ct = default) {
            Calls++;
            return Task.FromResult(12.50m);
        }
    }

    private sealed record ProbeRequest : IRequest<string>;

    private sealed class ScopedContextDependency
    {
        public string Value { get; set; } = "host";
    }

    private sealed class ScopedPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["probe"] = source.GetRequiredService<ScopedContextDependency>().Value;
        }

        public ValueTask RestoreAsync(
            IReadOnlyDictionary<string, string?> items,
            IServiceProvider                     target,
            CancellationToken                    ct = default) => ValueTask.CompletedTask;
    }
}
