using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;

namespace Schemata.Messaging.RabbitMq.Runtime;

/// <summary>
///     Process-wide RabbitMQ request transport owning the shared exclusive reply queue,
///     correlation routing consumer, and bounded publish channel pool.
/// </summary>
internal sealed class RabbitMqRequestTransport : IAsyncDisposable
{
    private readonly ConcurrentBag<PublishChannel>         _channelPool = [];
    private readonly IRabbitMqConnectionProvider           _connections;
    private readonly CorrelationTracker                    _correlation;
    private          int                                   _disposed;
    private readonly SemaphoreSlim                         _initialization = new(1, 1);
    private readonly JsonSerializerOptions                 _json;
    private readonly ILogger<RabbitMqRequestTransport>?    _logger;
    private readonly IOptions<RabbitMqRequestOptions>               _options;
    private readonly ConcurrentDictionary<string, PendingCancellation> _pendingCancellations = new(StringComparer.Ordinal);
    private          int                                            _pooledCount;
    private          ReplySession?                         _replySession;
    private readonly ConcurrentDictionary<string, Type>    _replyTypes = new(StringComparer.Ordinal);

    public RabbitMqRequestTransport(
        IOptions<RabbitMqRequestOptions>   options,
        IRabbitMqConnectionProvider        connections,
        CorrelationTracker                 correlation,
        IOptions<JsonSerializerOptions>?   json   = null,
        ILogger<RabbitMqRequestTransport>? logger = null
    ) {
        _options     = options;
        _connections = connections;
        _correlation = correlation;
        _json        = json?.Value ?? new JsonSerializerOptions();
        _logger      = logger;
    }

    #region IAsyncDisposable Members

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) {
            return;
        }

        CancelPendingRequests();

        await _initialization.WaitAsync();
        try {
            if (_replySession is { } session) {
                _replySession = null;
                await DisposeReplySessionAsync(session);
            }

            await DrainChannelPoolAsync();
        } finally {
            _initialization.Release();
        }
    }

    #endregion

    public async Task<TResponse> SendAsync<TRequest, TResponse>(
        TRequest          request,
        MessageContext?   context,
        CancellationToken ct = default
    )
        where TRequest : IRequest<TResponse> {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var binding = _options.Value.Require(typeof(TRequest));

        var replySession = await EnsureReplyQueueAsync(ct);

        var tcs           = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var correlationId = _correlation.Track(tcs, TimeSpan.FromMilliseconds(_options.Value.RequestTimeoutMs));

        try {
            _replyTypes[correlationId]           = typeof(TResponse);
            _pendingCancellations[correlationId] = new(replySession, () => {
                if (_correlation.Abandon(correlationId)) {
                    tcs.TrySetCanceled();
                }
            });

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!replySession.IsActive) {
                throw new OperationCanceledException("RabbitMQ reply channel closed before publish.", ct);
            }

            var props = new BasicProperties {
                ContentType   = "application/json",
                DeliveryMode  = DeliveryModes.Persistent,
                ReplyTo       = replySession.QueueName,
                CorrelationId = correlationId,
                Headers       = MessageContextHeaders.Write(context?.Items),
            };

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, _json));

            var channel  = await RentPublishChannelAsync(ct);
            var returned = false;
            try {
                var options = _options.Value;
                var exchange = options.ExchangeName;
                var declaration = (exchange, options.ExchangeType);
                if (!channel.Exchanges.Contains(declaration)) {
                    await channel.Channel.ExchangeDeclareAsync(exchange, declaration.ExchangeType, true, cancellationToken: ct);
                    channel.Exchanges.Add(declaration);
                }

                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (tcs.Task.IsCompleted || !replySession.IsActive) {
                    throw new OperationCanceledException("RabbitMQ reply channel closed before publish.", ct);
                }

                if (channel.IsRetired) {
                    throw new InvalidOperationException("RabbitMQ publish channel closed before publish.");
                }
                await channel.Channel.BasicPublishAsync(exchange, binding.Name, true, props, body, ct);
                await ReturnPublishChannelAsync(channel);
                returned = true;
            } finally {
                if (!returned) {
                    await DisposeChannelQuietlyAsync(channel);
                }
            }

            return await tcs.Task.WaitAsync(ct);
        } finally {
            _pendingCancellations.TryRemove(correlationId, out _);
            _replyTypes.TryRemove(correlationId, out _);

            // The entry's timeout would otherwise fire a TimeoutException at a wrapper nobody
            // observes any more.
            if (_correlation.Abandon(correlationId)) {
                tcs.TrySetCanceled(ct);
            }
        }
    }

    private async ValueTask<ReplySession> EnsureReplyQueueAsync(CancellationToken ct) {
        if (Volatile.Read(ref _replySession) is { IsActive: true } existing) {
            return existing;
        }

        await _initialization.WaitAsync(ct);
        try {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_replySession is { IsActive: true } initialized) {
                return initialized;
            }

            if (_replySession is { } stale) {
                _replySession = null;
                await DisposeReplySessionAsync(stale);
            }

            var connection = await _connections.GetConnectionAsync(ct);

            IChannel?                             channel    = null;
            AsyncEventingBasicConsumer?           consumer   = null;
            AsyncEventHandler<ShutdownEventArgs>? onShutdown = null;
            try {
                channel = await connection.CreateChannelAsync(cancellationToken: ct);
                var replyQueueName = $"reply.{Guid.NewGuid():n}";

                // Exclusive + auto-delete: the reply queue belongs to this transport instance, and
                // replies reach it through the default exchange keyed by the queue name, so no
                // binding and no response-side wire name are needed.
                await channel.QueueDeclareAsync(replyQueueName, false, true, true, cancellationToken: ct);

                consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += HandleReplyAsync;

                ReplySession? createdSession = null;
                onShutdown = (_, _) => {
                    if (createdSession is not null && createdSession.TryMarkClosed()) {
                        CancelPendingRequests(createdSession);
                    }

                    return Task.CompletedTask;
                };
                createdSession = new(channel, replyQueueName, consumer, onShutdown);
                channel.ChannelShutdownAsync += onShutdown;

                await channel.BasicConsumeAsync(replyQueueName, true, consumer, ct);
                Volatile.Write(ref _replySession, createdSession);
                return createdSession;
            } catch {
                if (consumer is not null) {
                    consumer.ReceivedAsync -= HandleReplyAsync;
                }

                if (channel is not null) {
                    if (onShutdown is not null) {
                        channel.ChannelShutdownAsync -= onShutdown;
                    }

                    await DisposeChannelQuietlyAsync(channel);
                }

                throw;
            }
        } finally {
            _initialization.Release();
        }
    }

    private async ValueTask<PublishChannel> RentPublishChannelAsync(CancellationToken ct) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        while (_channelPool.TryTake(out var pooled)) {
            Interlocked.Decrement(ref _pooledCount);
            if (Volatile.Read(ref _disposed) == 0 && pooled.IsOpen) {
                return pooled;
            }

            await DisposeChannelQuietlyAsync(pooled);
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connection = await _connections.GetConnectionAsync(ct);
        return new(await connection.CreateChannelAsync(new(true, true), ct));
    }

    private async ValueTask ReturnPublishChannelAsync(PublishChannel channel) {
        if (Volatile.Read(ref _disposed) != 0 || !channel.IsOpen) {
            await DisposeChannelQuietlyAsync(channel);
            return;
        }

        var maxPool = Math.Max(0, _options.Value.MaxChannelPoolSize);
        while (true) {
            var current = Volatile.Read(ref _pooledCount);
            if (current >= maxPool) {
                await DisposeChannelQuietlyAsync(channel);
                return;
            }

            if (Interlocked.CompareExchange(ref _pooledCount, current + 1, current) == current) {
                if (Volatile.Read(ref _disposed) != 0 || !channel.IsOpen) {
                    Interlocked.Decrement(ref _pooledCount);
                    await DisposeChannelQuietlyAsync(channel);
                    return;
                }

                _channelPool.Add(channel);
                if (Volatile.Read(ref _disposed) != 0) {
                    await DrainChannelPoolAsync();
                }

                return;
            }
        }
    }

    private async ValueTask DrainChannelPoolAsync() {
        while (_channelPool.TryTake(out var pooled)) {
            Interlocked.Decrement(ref _pooledCount);
            await DisposeChannelQuietlyAsync(pooled);
        }
    }

    private void CancelPendingRequests(ReplySession? session = null) {
        foreach (var (key, entry) in _pendingCancellations) {
            if (session is not null && !ReferenceEquals(entry.Session, session)) {
                continue;
            }

            if (_pendingCancellations.TryRemove(key, out var removed)) {
                _replyTypes.TryRemove(key, out _);
                removed.Cancel();
            }
        }
    }

    private async ValueTask DisposeReplySessionAsync(ReplySession session) {
        session.Consumer.ReceivedAsync       -= HandleReplyAsync;
        session.Channel.ChannelShutdownAsync -= session.Shutdown;

        try {
            await session.Channel.CloseAsync();
        } catch (Exception ex) {
            _logger?.LogDebug(ex, "Failed to close RabbitMQ reply channel.");
        }

        await DisposeChannelQuietlyAsync(session.Channel);
    }

    private ValueTask DisposeChannelQuietlyAsync(PublishChannel channel) {
        channel.Channel.ChannelShutdownAsync -= channel.OnShutdown;
        return DisposeChannelQuietlyAsync(channel.Channel);
    }

    private async ValueTask DisposeChannelQuietlyAsync(IChannel channel) {
        try {
            await channel.DisposeAsync();
        } catch (Exception ex) {
            _logger?.LogDebug(ex, "Failed to dispose RabbitMQ channel.");
        }
    }

    private Task HandleReplyAsync(object sender, BasicDeliverEventArgs ea) {
        var correlationId = ea.BasicProperties.CorrelationId;
        if (string.IsNullOrEmpty(correlationId) || !_replyTypes.TryGetValue(correlationId, out var responseType)) {
            return Task.CompletedTask;
        }

        try {
            var body = Encoding.UTF8.GetString(ea.Body.Span);

            // The broker boxes header values; a hand-rolled publisher may emit the flag as a string.
            if (ea.BasicProperties.Headers?.TryGetValue(RequestErrorHeaders.RemoteError, out var flagged) == true
             && flagged is true or "true" or "True") {
                var error = JsonSerializer.Deserialize<RemoteRequestError>(body, _json);
                _correlation.Fail(correlationId, new RemoteRequestException(error?.Reason ?? "internal", null));
            } else {
                var response = JsonSerializer.Deserialize(body, responseType, _json);
                _correlation.Complete(correlationId, response);
            }
        } catch (Exception ex) {
            _correlation.Fail(correlationId, ex);
        }

        return Task.CompletedTask;
    }

    private sealed class PublishChannel
    {
        private int _closed;

        public PublishChannel(IChannel channel) {
            Channel = channel;
            channel.ChannelShutdownAsync += OnShutdown;
        }

        public IChannel Channel { get; }

        public HashSet<(string Name, string Type)> Exchanges { get; } = [];

        public bool IsRetired => Volatile.Read(ref _closed) != 0;

        public bool IsOpen => !IsRetired && Channel.IsOpen;

        public Task OnShutdown(object sender, ShutdownEventArgs args) {
            // A recovered IChannel can become open again while representing a new broker channel.
            Interlocked.Exchange(ref _closed, 1);
            return Task.CompletedTask;
        }
    }

    private readonly record struct PendingCancellation(ReplySession Session, Action Cancel);

    private sealed class ReplySession
    {
        private int _closed;

        public ReplySession(
            IChannel                             channel,
            string                               queueName,
            AsyncEventingBasicConsumer           consumer,
            AsyncEventHandler<ShutdownEventArgs> shutdown
        ) {
            Channel   = channel;
            QueueName = queueName;
            Consumer  = consumer;
            Shutdown  = shutdown;
        }

        public IChannel Channel { get; }

        public string QueueName { get; }

        public AsyncEventingBasicConsumer Consumer { get; }

        public AsyncEventHandler<ShutdownEventArgs> Shutdown { get; }

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public bool IsActive => !IsClosed && Channel.IsOpen;

        public bool TryMarkClosed() => Interlocked.Exchange(ref _closed, 1) == 0;
    }
}
