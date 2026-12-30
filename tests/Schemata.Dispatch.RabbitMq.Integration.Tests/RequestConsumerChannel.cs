using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

internal sealed class RequestConsumerChannel : IDisposable
{
    public const string DefaultServiceName = "test-service";
    public const string DefaultReplyTo     = "amq.rabbitmq.reply-to.test-42";

    private readonly ServiceProvider                           _dpHost;
    private readonly TaskCompletionSource<IAsyncBasicConsumer> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal RequestConsumerChannel(string serviceName = DefaultServiceName, TimeProvider? clock = null) {
        var dpServices = new ServiceCollection();
        dpServices.AddDataProtection()
                  .SetApplicationName($"Schemata.RequestConsumerChannel.{serviceName}")
                  .UseEphemeralDataProtectionProvider();
        _dpHost            = dpServices.BuildServiceProvider();
        ProtectionProvider = _dpHost.GetRequiredService<IDataProtectionProvider>();
        Protection         = new RequestProtection(ProtectionProvider, serviceName, clock);

        Channel = Create(_ready);
        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(Channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        Connections = connections.Object;
    }

    internal Mock<IChannel> Channel { get; }

    internal IRabbitMqConnectionProvider Connections { get; }

    internal IDataProtectionProvider ProtectionProvider { get; }

    internal RequestProtection Protection { get; }

    internal byte[] ProtectRequest(
        string           contract,
        string           correlationId = "corr-42",
        DateTimeOffset?  deadline      = null,
        MessageContext?  context       = null,
        RequestIdentity? caller        = null,
        JsonElement?     body          = null
    ) {
        var payload  = body ?? JsonSerializer.SerializeToElement(new { });
        var envelope = new RequestEnvelope(
            contract,
            correlationId,
            deadline ?? DateTimeOffset.UtcNow.AddMinutes(1),
            context,
            caller,
            payload);
        return Protection.ProtectRequest(envelope);
    }

    internal IServiceCollection AddConsumer(
        IServiceCollection services, IRabbitMqConnectionProvider? connections = null, Action<RabbitMqRequestOptions>? configure = null
    ) {
        services.AddSingleton(ProtectionProvider);
        services.AddSingleton(connections ?? Connections);
        return services.AddRabbitMqRequestDispatcher(options => {
            options.ServiceName = DefaultServiceName;
            options.QueueName = "requests";
            configure?.Invoke(options);
        });
    }

    internal async Task DeliverAsync(
        IHostedService              host,
        string                      routingKey    = "ping",
        string                      correlationId = "corr-42",
        string                      replyTo       = DefaultReplyTo,
        string                      contentType   = "application/octet-stream",
        byte[]?                     bodyOverride  = null,
        MessageContext?             context       = null,
        RequestIdentity?            caller        = null,
        Dictionary<string, object?>? headers      = null
    ) {
        await host.StartAsync(CancellationToken.None);
        try {
            var consumer = await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var body     = bodyOverride ?? ProtectRequest(routingKey, correlationId, context: context, caller: caller);
            var props = new BasicProperties {
                ReplyTo       = replyTo,
                CorrelationId = correlationId,
                ContentType   = contentType,
                Headers       = headers,
            };
            await consumer.HandleBasicDeliverAsync(
                "consumer-tag", 42, false, "schemata.requests", routingKey,
                props, body, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        } finally {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await host.StopAsync(timeout.Token);
        }
    }

    internal static Mock<IChannel> Create(TaskCompletionSource<IAsyncBasicConsumer> ready) {
        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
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

    public void Dispose() {
        _dpHost.Dispose();
    }
}
