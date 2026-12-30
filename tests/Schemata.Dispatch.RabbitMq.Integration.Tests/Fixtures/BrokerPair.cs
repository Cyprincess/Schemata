using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Schemata.Dispatch.RabbitMq;
using Schemata.Transport.RabbitMq;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;

/// <summary>Captured AMQP frame exchanged at the simulated broker boundary.</summary>
internal sealed record CapturedBrokerFrame(
    string          Exchange,
    string          RoutingKey,
    bool            Mandatory,
    BasicProperties Properties,
    byte[]          Body,
    ulong           DeliveryTag = 0
);

/// <summary>
///     In-memory Moq network boundary connecting an independent client DI container and worker DI
///     container through RabbitMQ <see cref="IChannel" /> callbacks without implementing Dispatch.
///     Shares only an ephemeral <see cref="IDataProtectionProvider" /> between the two hosts.
/// </summary>
internal sealed class BrokerPair : IDisposable
{
    private readonly ServiceProvider                 _dpHost;
    private readonly IDataProtectionProvider         _protection;
    private readonly string                          _serviceName;
    private readonly string                          _queueName;
    private readonly object                          _gate = new();
    private readonly HashSet<string>                 _bindings = new(StringComparer.Ordinal);
    private readonly List<CapturedBrokerFrame>       _requests = [];
    private readonly List<CapturedBrokerFrame>       _replies = [];
    private readonly List<ulong>                     _acks = [];
    private readonly List<ulong>                     _nacks = [];
    private readonly Channel<CapturedBrokerFrame>    _pendingRequests = Channel.CreateUnbounded<CapturedBrokerFrame>();
    private readonly Channel<CapturedBrokerFrame>    _pendingReplies = Channel.CreateUnbounded<CapturedBrokerFrame>();
    private readonly List<(ulong Tag, TaskCompletionSource<ulong> Completion)> _ackWaiters = [];
    private readonly TaskCompletionSource<IAsyncBasicConsumer>        _workerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IAsyncBasicConsumer>        _clientReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception>                  _forwardingFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long      _nextDeliveryTag;
    private long      _nextReplySuffix;
    private bool      _dropNextReply;
    private IChannel? _clientChannel;
    private IChannel? _workerChannel;

    public BrokerPair(string serviceName = "schemata-test-service", string queueName = "requests", bool autoForward = false) {
        _serviceName = serviceName;
        _queueName   = queueName;
        AutoForward  = autoForward;

        var services = new ServiceCollection();
        services.AddDataProtection()
                .SetApplicationName($"Schemata.BrokerPair.{serviceName}")
                .UseEphemeralDataProtectionProvider();
        _dpHost     = services.BuildServiceProvider();
        _protection = _dpHost.GetRequiredService<IDataProtectionProvider>();

        ClientConnections = CreateClientConnections();
        WorkerConnections = CreateWorkerConnections();
    }

    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(15);

    public bool AutoForward { get; set; }

    public IDataProtectionProvider ProtectionProvider => _protection;

    public IRabbitMqConnectionProvider ClientConnections { get; }

    public IRabbitMqConnectionProvider WorkerConnections { get; }

    public Action<BasicProperties>? MutateInboundRequestProperties { get; set; }

    public Func<ulong, CancellationToken, Task>? OnBeforeAckAsync { get; set; }

    public Task? RequestConfirmation { get; set; }

    public IReadOnlyList<CapturedBrokerFrame> Requests {
        get {
            lock (_gate) {
                return _requests.ToArray();
            }
        }
    }

    public IReadOnlyList<CapturedBrokerFrame> Replies {
        get {
            lock (_gate) {
                return _replies.ToArray();
            }
        }
    }

    public IReadOnlyList<ulong> Acknowledgements {
        get {
            lock (_gate) {
                return _acks.ToArray();
            }
        }
    }

    public IReadOnlyList<ulong> Rejections {
        get {
            lock (_gate) {
                return _nacks.ToArray();
            }
        }
    }

    public IReadOnlySet<string> Bindings {
        get {
            lock (_gate) {
                return new HashSet<string>(_bindings, StringComparer.Ordinal);
            }
        }
    }

    public void DropNextReply() {
        lock (_gate) {
            _dropNextReply = true;
        }
    }

    public void ConfigureClient(IServiceCollection services, Action<RabbitMqRequestOptions>? configure = null) {
        services.Replace(ServiceDescriptor.Singleton(_protection));
        services.Replace(ServiceDescriptor.Singleton(ClientConnections));
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => {
            options.ServiceName = _serviceName;
            options.QueueName   = string.Empty;
            configure?.Invoke(options);
        });
    }

    public void ConfigureWorker(IServiceCollection services, Action<RabbitMqRequestOptions>? configure = null) {
        services.Replace(ServiceDescriptor.Singleton(_protection));
        services.Replace(ServiceDescriptor.Singleton(WorkerConnections));
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => {
            options.ServiceName = _serviceName;
            options.QueueName   = _queueName;
            configure?.Invoke(options);
        });
    }

    public static BackgroundService GetWorker(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<BackgroundService>()
            .Single(service => service.GetType().Name == "RabbitMqRequestConsumerHost");

    public static Task GetExecution(BackgroundService worker) =>
        worker.ExecuteTask ?? throw new InvalidOperationException("RabbitMQ request consumer did not start.");

    public async Task WaitForWorkerReadyAsync(Task worker, TimeSpan timeout, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        var ready = _workerReady.Task;
        if (await Task.WhenAny(worker, ready).WaitAsync(timeout, ct) == worker) {
            await worker;
            throw new InvalidOperationException("RabbitMQ request consumer stopped before registration.");
        }

        await ready;
    }

    public async Task RunWorkerAsync(
        IServiceProvider services, TimeSpan timeout, CancellationToken ct, Func<CancellationToken, Task> run,
        IEnumerable<IHostedService>? hosted = null,
        (Func<CancellationToken, Task> Start, Func<CancellationToken, Task> Stop)? prerequisite = null
    ) {
        var worker = GetWorker(services);
        var stop = new Stack<Func<Task>>();
        Exception? failure = null;
        try {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
                startup.CancelAfter(timeout);
                if (prerequisite is { } lifecycle) {
                    stop.Push(() => BoundedCleanupAsync(lifecycle.Stop));
                    await lifecycle.Start(startup.Token).WaitAsync(startup.Token);
                }

                foreach (var service in hosted ?? [worker]) {
                    stop.Push(() => BoundedCleanupAsync(service.StopAsync));
                    await service.StartAsync(startup.Token).WaitAsync(startup.Token);
                }

                await WaitForWorkerReadyAsync(GetExecution(worker), timeout, startup.Token);
            }

            using var requests = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requests.CancelAfter(timeout);
            await run(requests.Token).WaitAsync(requests.Token);
        } catch (Exception ex) {
            failure = ex;
            throw;
        } finally {
            await CleanupAsync(failure, stop);
        }
    }

    internal static async Task BoundedCleanupAsync(Func<CancellationToken, Task> cleanup) {
        using var budget = new CancellationTokenSource(Timeout);
        await Task.Run(() => cleanup(budget.Token)).WaitAsync(Timeout);
    }

    internal static async Task CleanupAsync(Exception? primary, IEnumerable<Func<Task>> cleanup) {
        List<Exception>? failures = null;
        foreach (var step in cleanup) {
            try {
                await step();
            } catch (Exception error) {
                (failures ??= []).Add(error);
            }
        }

        if (failures is null) return;
        if (primary is not null) failures.Insert(0, primary);
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(failures);
    }

    public async Task<T> ObserveDispatchAsync<T>(Task<T> request, CancellationToken ct) {
        if (await Task.WhenAny(request, _forwardingFailure.Task).WaitAsync(ct) == _forwardingFailure.Task) {
            throw new InvalidOperationException("The simulated broker could not forward the request or reply.", await _forwardingFailure.Task);
        }

        return await request;
    }

    public async Task DeliverAsync(CancellationToken ct = default) {
        var worker = await _workerReady.Task.WaitAsync(ct);
        var frame  = await _pendingRequests.Reader.ReadAsync(ct);
        await DeliverFrameToWorkerAsync(worker, frame, frame.DeliveryTag, ct);
    }

    public async Task<ulong> RedeliverLastRequestAsync(CancellationToken ct = default) {
        var worker = await _workerReady.Task.WaitAsync(ct);
        CapturedBrokerFrame frame;
        lock (_gate) {
            if (_requests.Count == 0) {
                throw new InvalidOperationException("No captured request to redeliver.");
            }

            frame = _requests[^1];
        }

        var deliveryTag = NextDeliveryTag();
        await DeliverFrameToWorkerAsync(worker, frame, deliveryTag, ct, redelivered: true);
        return deliveryTag;
    }

    public async Task ReplyAsync(CancellationToken ct = default) {
        var client = await _clientReady.Task.WaitAsync(ct);
        var frame  = await _pendingReplies.Reader.ReadAsync(ct);
        await client.HandleBasicDeliverAsync(
            "client-direct",
            NextDeliveryTag(),
            redelivered: false,
            exchange: string.Empty,
            routingKey: frame.RoutingKey,
            properties: CloneProperties(frame.Properties, frame.Properties.ReplyTo),
            body: frame.Body,
            cancellationToken: ct);
    }

    public ValueTask<CapturedBrokerFrame> DropNextReplyAsync(CancellationToken ct = default) =>
        _pendingReplies.Reader.ReadAsync(ct);

    public async Task<ulong> WaitForAckAsync(ulong deliveryTag, TimeSpan timeout, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<ulong> completion;
        lock (_gate) {
            if (_acks.Contains(deliveryTag)) return deliveryTag;

            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ackWaiters.Add((deliveryTag, completion));
        }

        try {
            return await completion.Task.WaitAsync(timeout, ct);
        } finally {
            lock (_gate) {
                _ackWaiters.Remove((deliveryTag, completion));
            }
        }
    }

    public void Dispose() {
        _clientReady.TrySetCanceled();
        _workerReady.TrySetCanceled();
        _pendingRequests.Writer.TryComplete();
        _pendingReplies.Writer.TryComplete();
        _dpHost.Dispose();
    }

    private ulong NextDeliveryTag() => (ulong)Interlocked.Increment(ref _nextDeliveryTag);

    private async Task DeliverFrameToWorkerAsync(
        IAsyncBasicConsumer worker,
        CapturedBrokerFrame frame,
        ulong               deliveryTag,
        CancellationToken   ct,
        bool                redelivered = false
    ) {
        var suffix = Interlocked.Increment(ref _nextReplySuffix);
        var replyAddress = string.Equals(frame.Properties.ReplyTo, "amq.rabbitmq.reply-to", StringComparison.Ordinal)
            ? $"amq.rabbitmq.reply-to.test-{suffix}"
            : frame.Properties.ReplyTo;

        var inboundProps = CloneProperties(frame.Properties, replyAddress);
        MutateInboundRequestProperties?.Invoke(inboundProps);

        await worker.HandleBasicDeliverAsync(
            "worker-ctag",
            deliveryTag,
            redelivered,
            frame.Exchange,
            frame.RoutingKey,
            inboundProps,
            frame.Body,
            ct);
    }

    private IRabbitMqConnectionProvider CreateClientConnections() {
        var isOpen  = true;
        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(() => isOpen);
        channel.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (_, _, _, _, _, _, consumer, _) => _clientReady.TrySetResult(consumer))
               .ReturnsAsync("client-direct");
        channel.Setup(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns(async (string exchange, string rk, bool mandatory, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken publishCt) => {
                   var frame = new CapturedBrokerFrame(exchange, rk, mandatory, CloneProperties(props, props.ReplyTo), body.ToArray(), NextDeliveryTag());
                   lock (_gate) {
                       _requests.Add(frame);
                       if (_bindings.Count != 0 && !_bindings.Contains(rk) && mandatory) {
                           throw new PublishException(1, isReturn: true);
                       }
                   }

                   if (!AutoForward) {
                       await _pendingRequests.Writer.WriteAsync(frame, publishCt);
                   } else {
                       RunIsolated(async () => {
                           var worker = await _workerReady.Task;
                           await DeliverFrameToWorkerAsync(worker, frame, frame.DeliveryTag, CancellationToken.None);
                       });
                   }

                   if (RequestConfirmation is { } confirmation) await confirmation;
               });
        channel.Setup(c => c.DisposeAsync())
               .Callback(() => isOpen = false)
               .Returns(ValueTask.CompletedTask);

        _clientChannel = channel.Object;

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .Returns((CreateChannelOptions _, CancellationToken _) => {
                      isOpen = true;
                      return Task.FromResult(_clientChannel);
                  });

        var provider = new Mock<IRabbitMqConnectionProvider>();
        provider.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(connection.Object);
        return provider.Object;
    }

    private IRabbitMqConnectionProvider CreateWorkerConnections() {
        var isOpen  = true;
        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(() => isOpen);
        channel.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        channel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk(_queueName, 0, 0));
        channel.Setup(c => c.QueueBindAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, string, IDictionary<string, object?>?, bool, CancellationToken>(
                   (_, _, rk, _, _, _) => {
                       lock (_gate) {
                           _bindings.Add(rk);
                       }
                   })
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicQosAsync(It.IsAny<uint>(), It.IsAny<ushort>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (_, _, _, _, _, _, consumer, _) => _workerReady.TrySetResult(consumer))
               .ReturnsAsync("worker-ctag");
        channel.Setup(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns((string exchange, string rk, bool mandatory, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken publishCt) => {
                   var frame = new CapturedBrokerFrame(exchange, rk, mandatory, CloneProperties(props, props.ReplyTo), body.ToArray());
                   var forward = AutoForward;
                   lock (_gate) {
                       _replies.Add(frame);
                       if (forward && _dropNextReply) {
                           _dropNextReply = false;
                           return ValueTask.CompletedTask;
                       }
                   }

                   if (!forward) return _pendingReplies.Writer.WriteAsync(frame, publishCt);

                   RunIsolated(async () => {
                       var client = await _clientReady.Task;
                       await client.HandleBasicDeliverAsync(
                           "client-direct",
                           NextDeliveryTag(),
                           redelivered: false,
                           exchange: string.Empty,
                           routingKey: frame.RoutingKey,
                           properties: CloneProperties(frame.Properties, frame.Properties.ReplyTo),
                           body: frame.Body,
                           cancellationToken: CancellationToken.None);
                   });
                   return ValueTask.CompletedTask;
               });
        channel.Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns((ulong tag, bool _, CancellationToken ct) => AcknowledgeAsync(tag, ct));
        channel.Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Callback<ulong, bool, bool, CancellationToken>((tag, _, _, _) => {
                   lock (_gate) {
                       _nacks.Add(tag);
                   }
               })
               .Returns(ValueTask.CompletedTask);
        channel.Setup(c => c.DisposeAsync())
               .Callback(() => isOpen = false)
               .Returns(ValueTask.CompletedTask);

        _workerChannel = channel.Object;

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .Returns((CreateChannelOptions _, CancellationToken _) => {
                      isOpen = true;
                      return Task.FromResult(_workerChannel);
                  });

        var provider = new Mock<IRabbitMqConnectionProvider>();
        provider.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(connection.Object);
        return provider.Object;
    }

    private async ValueTask AcknowledgeAsync(ulong tag, CancellationToken ct) {
        if (OnBeforeAckAsync is { } beforeAck) await beforeAck(tag, ct);
        lock (_gate) {
            _acks.Add(tag);
            foreach (var waiter in _ackWaiters) {
                if (waiter.Tag == tag) waiter.Completion.TrySetResult(tag);
            }
        }
    }

    private void RunIsolated(Func<Task> work) {
        using (ExecutionContext.SuppressFlow()) {
            _ = Task.Run(async () => {
                try {
                    await work();
                } catch (Exception error) {
                    _forwardingFailure.TrySetResult(error);
                }
            });
        }
    }

    private static BasicProperties CloneProperties(BasicProperties source, string? replyTo) {
        var copy = new BasicProperties {
            ContentType   = source.ContentType,
            DeliveryMode  = source.DeliveryMode,
            CorrelationId = source.CorrelationId,
            ReplyTo       = replyTo,
            MessageId     = source.MessageId,
            Type          = source.Type,
        };
        if (source.Headers is { Count: > 0 } headers) {
            copy.Headers = new Dictionary<string, object?>(headers, StringComparer.Ordinal);
        }

        return copy;
    }
}
