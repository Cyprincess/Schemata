using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Tenancy;
using Schemata.Transport.RabbitMq;
using Xunit;

using static Schemata.TestFixtures.TenantEventFixture;

namespace Schemata.Event.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantEventReceiverShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivery_Acknowledges_Under_The_Restored_Tenant_Or_Rejects_And_Records_The_Failure(bool fail) {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var (root, uid, observations) = await CreateAsync(connection, fail);
        await using var ownedRoot = root;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;

        var ready        = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel      = CreateChannelMock(ready);
        var brokerConn   = new Mock<IConnection>();
        brokerConn.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var brokerConns  = new Mock<IRabbitMqConnectionProvider>();
        brokerConns.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .Returns(new ValueTask<IConnection>(brokerConn.Object));
        var logger       = new RecordingLogger<RabbitMqConsumerHost>();
        var consumerOpts = new RabbitMqEventOptions { QueueName = "tenant.events" };
        consumerOpts.EventNames.Add("notice");

        using var receiver = new RabbitMqConsumerHost(root, brokerConns.Object, consumerOpts,
            Options.Create(new JsonSerializerOptions()), logger: logger);
        try {
            await receiver.StartAsync(ct);
            var consumer = await ready.Task.WaitAsync(ct);

            Task Deliver(ulong tag, string? identity) => consumer.HandleBasicDeliverAsync(
                "consumer",
                tag,
                false,
                "schemata.events",
                "notice",
                new BasicProperties {
                    MessageId = $"evt-{tag}",
                    Headers   = MessageContextHeaders.Write(new Dictionary<string, string?> { [TenancyConstants.Messaging.TenantIdKey] = identity }),
                },
                Encoding.UTF8.GetBytes("{}"),
                ct);

            await Deliver(1, uid.ToString("D"));
            if (fail) {
                channel.Verify(c => c.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
                channel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Never);
                var logged = Assert.IsType<AggregateException>(Assert.Single(logger.Errors));
                Assert.Equal(new[] { observations.HandlerFailure, observations.CleanupFailure }, logged.Flatten().InnerExceptions);
            } else {
                channel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
                channel.Verify(c => c.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Never);
                Assert.Empty(logger.Errors);
            }

            logger.Errors.Clear();
            await Deliver(2, "malformed");

            channel.Verify(c => c.BasicNackAsync(2, false, false, It.IsAny<CancellationToken>()), Times.Once);
            channel.Verify(c => c.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Never);
            Assert.IsType<TenantResolveException>(Assert.Single(logger.Errors));
            Assert.Equal((uid, (Guid?)uid), Assert.Single(observations.Handled));
            Assert.Equal((uid, (Guid?)uid), Assert.Single(observations.Disposed));
        } finally {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await receiver.StopAsync(cleanup.Token);
        }
    }

    [Fact]
    public async Task Selecting_Only_Event_RabbitMq_Keeps_Public_Requests_On_Local_Dispatcher() {
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var services    = new ServiceCollection();
        var builder     = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<Notice>("notice")
               .UseProducer(p => p.UseRabbitMq())
               .UseConsumer(c => c.UseRabbitMq(o => {
                   o.QueueName = "tenant.events";
                   o.EventNames.Add("notice");
               }));
        builder.Invoke(services);
        services.AddSingleton(connections.Object);
        services.AddScoped<IRequestHandler<LocalPingRequest, string>, LocalPingHandler>();

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var reply = await dispatcher.SendAsync<LocalPingRequest, string>(new("ok"));

        Assert.Equal("pong:ok", reply);
        connections.VerifyNoOtherCalls();
    }

    private static Mock<IChannel> CreateChannelMock(TaskCompletionSource<IAsyncBasicConsumer> ready) {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.QueueDeclareAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("tenant.events", 0, 0));
        channel.Setup(c => c.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicQosAsync(It.IsAny<uint>(), It.IsAny<ushort>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                (_, _, _, _, _, _, consumer, _) => ready.TrySetResult(consumer)).ReturnsAsync("consumer");
        channel.Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel;
    }

    public sealed record LocalPingRequest(string Value) : IRequest<string>;

    public sealed class LocalPingHandler : IRequestHandler<LocalPingRequest, string>
    {
        public Task<string> HandleAsync(LocalPingRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult($"pong:{request.Value}");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<Exception> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel                         logLevel,
            EventId                          eventId,
            TState                           state,
            Exception?                       exception,
            Func<TState, Exception?, string> formatter
        ) {
            if (logLevel >= LogLevel.Error && exception is not null) {
                Errors.Add(exception);
            }
        }
    }

}
