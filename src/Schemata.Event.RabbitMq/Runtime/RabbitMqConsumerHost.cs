using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Transport.RabbitMq;

namespace Schemata.Event.RabbitMq.Runtime;

/// <summary>
///     Background RabbitMQ consumer host owning one durable queue, an explicit ordinal event
///     allowlist, and its frozen <see cref="EventConsumptionScope" />.
/// </summary>
public sealed class RabbitMqConsumerHost : BackgroundService
{
    private readonly FrozenSet<string>              _allowedEvents;
    private readonly SemaphoreSlim                  _channelLock = new(1, 1);
    private readonly IRabbitMqConnectionProvider    _connections;
    private readonly JsonSerializerOptions          _json;
    private readonly ILogger<RabbitMqConsumerHost>? _logger;
    private readonly RabbitMqEventOptions           _options;
    private readonly EventConsumptionScope          _scope;
    private readonly IServiceProvider               _services;

    /// <summary>Initializes a RabbitMQ consumer host over its isolated topology snapshot and consumption scope.</summary>
    public RabbitMqConsumerHost(
        IServiceProvider                services,
        IRabbitMqConnectionProvider     connections,
        RabbitMqEventOptions            options,
        IOptions<JsonSerializerOptions> json,
        EventConsumptionScope?          scope  = null,
        ILogger<RabbitMqConsumerHost>?  logger = null
    ) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(json);

        ValidateConsumerOptions(options);

        _services      = services;
        _connections   = connections;
        _options       = options.Clone();
        _allowedEvents = _options.EventNames.ToFrozenSet(StringComparer.Ordinal);
        _json          = json.Value;
        _logger        = logger;
        _scope         = scope ?? new EventConsumptionScope(_options.QueueName, FrozenSet<string>.Empty);
    }

    internal static void ValidateConsumerOptions(RabbitMqEventOptions options) {
        if (string.IsNullOrWhiteSpace(options.ExchangeName)) {
            throw new ArgumentException("RabbitMQ consumer requires a non-empty ExchangeName.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ExchangeType)) {
            throw new ArgumentException("RabbitMQ consumer requires a non-empty ExchangeType.", nameof(options));
        }

        if (!string.Equals(options.ExchangeType, "topic", StringComparison.OrdinalIgnoreCase)
         && !string.Equals(options.ExchangeType, "direct", StringComparison.OrdinalIgnoreCase)
         && !string.Equals(options.ExchangeType, "fanout", StringComparison.OrdinalIgnoreCase)
         && !string.Equals(options.ExchangeType, "headers", StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException($"Unsupported RabbitMQ event exchange type '{options.ExchangeType}'.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.QueueName)) {
            throw new ArgumentException("RabbitMQ consumer requires an explicit non-empty QueueName.", nameof(options));
        }

        if (options.EventNames is null || options.EventNames.Count == 0) {
            throw new ArgumentException("RabbitMQ consumer requires a non-empty EventNames allowlist.", nameof(options));
        }

        var isTopic = string.Equals(options.ExchangeType, "topic", StringComparison.OrdinalIgnoreCase);
        foreach (var name in options.EventNames) {
            if (string.IsNullOrWhiteSpace(name)) {
                throw new ArgumentException("RabbitMQ consumer EventNames must not contain empty entries.", nameof(options));
            }

            if (isTopic && (name.Contains('*') || name.Contains('#'))) {
                throw new ArgumentException(
                    $"RabbitMQ topic binding '{name}' must be an exact stable event name without wildcard segments.",
                    nameof(options));
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct) {
        var initialDelay = TimeSpan.FromMilliseconds(Math.Max(1, _options.ReconnectInitialDelayMs));
        var maxDelay     = TimeSpan.FromMilliseconds(Math.Max(1, _options.ReconnectMaxDelayMs));
        if (maxDelay < initialDelay) {
            maxDelay = initialDelay;
        }

        var delay = initialDelay;
        while (!ct.IsCancellationRequested) {
            try {
                await RunSessionAsync(() => delay = initialDelay, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                _logger?.LogWarning(ex, "RabbitMQ event consumer session ended for queue '{Queue}'; reconnecting in {DelayMs}ms.", _options.QueueName, (int)delay.TotalMilliseconds);
            }

            if (ct.IsCancellationRequested) {
                break;
            }

            try {
                await Task.Delay(delay, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            }

            var nextMs = Math.Min(delay.TotalMilliseconds * 2, maxDelay.TotalMilliseconds);
            delay = TimeSpan.FromMilliseconds(nextMs);
        }
    }

    private async Task RunSessionAsync(Action onConnected, CancellationToken ct) {
        using var sessionCts   = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var       sessionToken = sessionCts.Token;
        var       sessionEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IConnection?                              connection           = null;
        IChannel?                                 channel              = null;
        AsyncEventingBasicConsumer?               consumer             = null;
        AsyncEventHandler<BasicDeliverEventArgs>? onReceived           = null;
        AsyncEventHandler<ConsumerEventArgs>?     onUnregistered       = null;
        AsyncEventHandler<ShutdownEventArgs>?     onChannelShutdown    = null;
        AsyncEventHandler<ShutdownEventArgs>?     onConnectionShutdown = null;

        try {
            connection = await _connections.GetConnectionAsync(sessionToken);
            onConnectionShutdown = (_, args) => {
                sessionEnded.TrySetException(new InvalidOperationException($"RabbitMQ connection closed: {args.ReplyText}"));
                return Task.CompletedTask;
            };
            connection.ConnectionShutdownAsync += onConnectionShutdown;

            channel = await connection.CreateChannelAsync(cancellationToken: sessionToken);
            onChannelShutdown = (_, args) => {
                sessionEnded.TrySetException(new InvalidOperationException($"RabbitMQ channel closed: {args.ReplyText}"));
                return Task.CompletedTask;
            };
            channel.ChannelShutdownAsync += onChannelShutdown;

            var exchange     = _options.ExchangeName;
            var exchangeType = _options.ExchangeType;
            var queue        = _options.QueueName;

            await channel.ExchangeDeclareAsync(exchange, exchangeType, durable: true, cancellationToken: sessionToken);
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: sessionToken);

            await BindQueueAsync(channel, queue, exchange, exchangeType, sessionToken);
            await channel.BasicQosAsync(0, _options.PrefetchCount, global: false, sessionToken);

            consumer = new AsyncEventingBasicConsumer(channel);
            onReceived = async (_, ea) => {
                var deliveryTag = ea.DeliveryTag;

                bool ack;
                try {
                    var outcome = await HandleDeliveryAsync(ea, sessionToken);
                    ack = outcome.Status is EventConsumptionStatus.Processed
                       or EventConsumptionStatus.Ignored
                       or EventConsumptionStatus.Handled;
                } catch (Exception ex) {
                    _logger?.LogError(ex, "Event delivery failed for queue '{Queue}' routing key '{RoutingKey}'.", _options.QueueName, ea.RoutingKey);
                    ack = false;
                }

                if (sessionToken.IsCancellationRequested) {
                    return;
                }

                try {
                    await _channelLock.WaitAsync(sessionToken);
                } catch (OperationCanceledException) when (sessionToken.IsCancellationRequested) {
                    return;
                }

                try {
                    if (sessionToken.IsCancellationRequested) {
                        return;
                    }

                    if (ack) {
                        await channel.BasicAckAsync(deliveryTag, multiple: false, sessionToken);
                    } else {
                        await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false, sessionToken);
                    }
                } catch (OperationCanceledException) when (sessionToken.IsCancellationRequested) {
                    return;
                } catch (Exception ex) {
                    sessionEnded.TrySetException(ex);
                    throw;
                } finally {
                    _channelLock.Release();
                }
            };
            consumer.ReceivedAsync += onReceived;
            onUnregistered = (_, _) => {
                if (!ct.IsCancellationRequested) {
                    sessionEnded.TrySetException(new InvalidOperationException("RabbitMQ cancelled the event consumer."));
                }

                return Task.CompletedTask;
            };
            consumer.UnregisteredAsync += onUnregistered;

            await channel.BasicConsumeAsync(queue, autoAck: false, consumer, sessionToken);
            onConnected();

            await sessionEnded.Task.WaitAsync(ct);
        } finally {
            sessionCts.Cancel();

            if (consumer is not null) {
                if (onReceived is not null) consumer.ReceivedAsync -= onReceived;
                if (onUnregistered is not null) consumer.UnregisteredAsync -= onUnregistered;
            }

            if (channel is not null && onChannelShutdown is not null) {
                channel.ChannelShutdownAsync -= onChannelShutdown;
            }

            if (connection is not null && onConnectionShutdown is not null) {
                connection.ConnectionShutdownAsync -= onConnectionShutdown;
            }

            if (channel is not null) {
                await _channelLock.WaitAsync(CancellationToken.None);
                try {
                    try {
                        await channel.DisposeAsync();
                    } catch (Exception ex) {
                        _logger?.LogDebug(ex, "Failed to dispose RabbitMQ event consumer channel for queue '{Queue}'.", _options.QueueName);
                    }
                } finally {
                    _channelLock.Release();
                }
            }
        }
    }

    private async Task BindQueueAsync(
        IChannel          channel,
        string            queue,
        string            exchange,
        string            exchangeType,
        CancellationToken ct
    ) {
        if (string.Equals(exchangeType, "topic", StringComparison.OrdinalIgnoreCase)
         || string.Equals(exchangeType, "direct", StringComparison.OrdinalIgnoreCase)) {
            foreach (var eventName in _allowedEvents.OrderBy(static n => n, StringComparer.Ordinal)) {
                await channel.QueueBindAsync(queue, exchange, eventName, cancellationToken: ct);
            }

            return;
        }

        if (string.Equals(exchangeType, "fanout", StringComparison.OrdinalIgnoreCase)) {
            await channel.QueueBindAsync(queue, exchange, string.Empty, cancellationToken: ct);
            return;
        }

        if (string.Equals(exchangeType, "headers", StringComparison.OrdinalIgnoreCase)) {
            // Deployers supply explicit headers bindings.
            return;
        }

        throw new InvalidOperationException($"Unsupported RabbitMQ event exchange type '{exchangeType}'.");
    }

    private async Task<EventConsumption> HandleDeliveryAsync(BasicDeliverEventArgs ea, CancellationToken ct) {
        ReadOnlyMemory<byte> body = ea.Body.IsEmpty ? ReadOnlyMemory<byte>.Empty : ea.Body.ToArray();
        var headers = ea.BasicProperties.Headers;
        var message = new MessageContext(MessageContextHeaders.Read(headers));
        var runner  = _services.GetRequiredService<IMessageExecutionScopeRunner>();

        return await runner.RunAsync(message, async (provider, token) => {
            var consumer      = provider.GetRequiredService<EventConsumer>();
            var registry      = provider.GetRequiredService<IEventTypeRegistry>();
            var eventTypeName = ea.RoutingKey;
            var eventId       = ea.BasicProperties.MessageId;
            var correlation   = EventCorrelationHeaders.Read(headers);

            // Validate contract, identity, metadata, and payload BEFORE checking the consumer
            // group's EventNames scope allowlist.
            if (string.IsNullOrWhiteSpace(eventTypeName)) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, null, body,
                    new InvalidOperationException("Received event message with empty routing key."), token);
            }

            var eventType = registry.Resolve(eventTypeName);
            if (eventType is null) {
                _logger?.LogWarning("Received message with unregistered routing key '{RoutingKey}' on queue '{Queue}'.", eventTypeName, _options.QueueName);
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, null, body,
                    new InvalidOperationException($"Unregistered event routing key '{eventTypeName}'."), token);
            }

            if (string.IsNullOrWhiteSpace(eventId)) {
                return await RejectAsync(consumer, provider, eventTypeName, null, correlation, null, body,
                    new InvalidOperationException($"Event '{eventTypeName}' is missing a valid MessageId."), token);
            }

            if (!string.IsNullOrWhiteSpace(ea.BasicProperties.Type)
             && !string.Equals(ea.BasicProperties.Type, eventTypeName, StringComparison.Ordinal)) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, null, body,
                    new InvalidOperationException($"Event metadata type '{ea.BasicProperties.Type}' conflicts with routing key '{eventTypeName}'."), token);
            }

            if (!IsCompatibleContentType(ea.BasicProperties.ContentType)) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, null, body,
                    new InvalidOperationException($"Event metadata content type '{ea.BasicProperties.ContentType}' is not compatible with JSON."), token);
            }

            if (!EventCorrelationHeaders.TryReadSource(headers, out var source)) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, null, body,
                    new InvalidOperationException($"Event '{eventTypeName}' has malformed source snapshot headers."), token);
            }

            if (body.IsEmpty) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, source, body,
                    new InvalidOperationException($"Event '{eventTypeName}' has an empty payload."), token);
            }

            IEvent?    eventForCtx = null;
            Exception? decodeError = null;
            try {
                if (JsonSerializer.Deserialize(body.Span, eventType, _json) is IEvent deserialized) {
                    eventForCtx = deserialized;
                } else {
                    decodeError = new InvalidOperationException($"Event payload for '{eventTypeName}' deserialized to null.");
                }
            } catch (Exception ex) {
                decodeError = ex;
            }

            if (eventForCtx is null) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, source, body,
                    decodeError ?? new InvalidOperationException($"Invalid event payload for '{eventTypeName}'."), token);
            }

            if (eventForCtx.GetType() != eventType) {
                return await RejectAsync(consumer, provider, eventTypeName, eventId, correlation, source, body,
                    new InvalidOperationException($"Event payload does not match the registered contract '{eventTypeName}'."), token);
            }

            var eventCtx = new EventContext(
                eventForCtx,
                eventTypeName,
                eventId,
                correlation,
                source,
                () => body);

            if (!_allowedEvents.Contains(eventTypeName)) {
                return await consumer.ObserveAsync(
                    eventCtx,
                    new(EventConsumptionStatus.Ignored, _scope.Name),
                    provider,
                    token);
            }

            return await consumer.ConsumeAsync(eventCtx, _scope, provider, token);
        }, ct);
    }

    private static bool IsCompatibleContentType(string? contentType) {
        if (string.IsNullOrWhiteSpace(contentType)) {
            return true;
        }

        var separator = contentType.IndexOf(';');
        var mediaType = (separator >= 0 ? contentType[..separator] : contentType).Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private Task<EventConsumption> RejectAsync(
        EventConsumer                        consumer,
        IServiceProvider                     provider,
        string?                              eventTypeName,
        string?                              eventId,
        IReadOnlyDictionary<string, string>? correlation,
        EventSourceSnapshot?                 source,
        ReadOnlyMemory<byte>                 body,
        Exception                            error,
        CancellationToken                    ct
    ) {
        var rejected = new EventContext(null, eventTypeName, eventId, correlation, source, () => body);
        return consumer.ObserveAsync(
            rejected,
            new(EventConsumptionStatus.Rejected, _scope.Name, error),
            provider,
            ct);
    }
}
