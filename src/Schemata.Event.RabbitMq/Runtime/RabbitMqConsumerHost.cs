using Schemata.Messaging.Skeleton;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Entities;
using Schemata.Transport.RabbitMq;

namespace Schemata.Event.RabbitMq.Runtime;

/// <summary>Background RabbitMQ consumer that dispatches broker messages into event handlers.</summary>
public sealed class RabbitMqConsumerHost : BackgroundService
{
    private readonly SemaphoreSlim                  _channelLock = new(1, 1);
    private readonly IRabbitMqConnectionProvider    _connections;
    private readonly JsonSerializerOptions          _json;
    private readonly ILogger<RabbitMqConsumerHost>? _logger;
    private readonly IOptions<RabbitMqEventOptions> _options;
    private readonly IServiceProvider               _services;

    /// <summary>Initializes a RabbitMQ consumer host over the configured broker topology.</summary>
    public RabbitMqConsumerHost(
        IServiceProvider               services,
        IRabbitMqConnectionProvider    connections,
        IOptions<RabbitMqEventOptions> options,
        IOptions<JsonSerializerOptions> json,
        ILogger<RabbitMqConsumerHost>? logger = null
    ) {
        _services    = services;
        _connections = connections;
        _options     = options;
        _json        = json.Value;
        _logger      = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct) {
        var initialDelay = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectInitialDelayMs));
        var maxDelay     = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectMaxDelayMs));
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
                _logger?.LogWarning(ex, "RabbitMQ event consumer session ended; reconnecting in {DelayMs}ms.", (int)delay.TotalMilliseconds);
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
        AsyncEventHandler<ConsumerEventArgs>?      onUnregistered       = null;
        AsyncEventHandler<ShutdownEventArgs>?     onChannelShutdown    = null;
        AsyncEventHandler<ShutdownEventArgs>?     onConnectionShutdown = null;

        try {
            // The connection is owned by the shared provider and outlives this host; only the channel
            // is ours to dispose.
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

            var exchange = _options.Value.ExchangeName;
            var queue    = _options.Value.QueueName;
            var dlx      = _options.Value.DeadLetterExchange;

            await channel.ExchangeDeclareAsync(exchange, _options.Value.ExchangeType, true, cancellationToken: sessionToken);

            // Declare the dead-letter exchange and bind the queue's x-dead-letter-exchange so the
            // broker fans out rejected messages (handler throw, unknown type, deserialization error)
            // into a topology operators can drain or replay from.
            var args = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(dlx)) {
                await channel.ExchangeDeclareAsync(dlx, "topic", true, cancellationToken: sessionToken);
                args["x-dead-letter-exchange"] = dlx;
                if (!string.IsNullOrWhiteSpace(_options.Value.DeadLetterRoutingKey)) {
                    args["x-dead-letter-routing-key"] = _options.Value.DeadLetterRoutingKey;
                }
            }

            await channel.QueueDeclareAsync(queue, true, false, false, args, cancellationToken: sessionToken);
            await channel.QueueBindAsync(queue, exchange, "#", cancellationToken: sessionToken);

            // Bounded prefetch: the broker stops sending new messages once the unacknowledged
            // window reaches PrefetchCount, providing per-consumer backpressure.
            await channel.BasicQosAsync(0, _options.Value.PrefetchCount, false, sessionToken);

            consumer = new AsyncEventingBasicConsumer(channel);
            onReceived = async (_, ea) => {
                var deliveryTag = ea.DeliveryTag;

                // Handler failures decide ack vs. nack; broker acknowledgement failures are transport
                // errors outside handler control.
                bool handled;
                try {
                    handled = await HandleMessageAsync(channel, ea, sessionToken);
                } catch (Exception ex) {
                    _logger?.LogError(ex, "Handler threw for routing key '{RoutingKey}', dead-lettering.", ea.RoutingKey);
                    handled = false;
                }

                await _channelLock.WaitAsync(sessionToken);
                try {
                    if (handled) {
                        await channel.BasicAckAsync(deliveryTag, false, sessionToken);
                    } else {
                        await channel.BasicNackAsync(deliveryTag, false, false, sessionToken);
                    }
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

            await channel.BasicConsumeAsync(queue, false, consumer, sessionToken);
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
                        _logger?.LogDebug(ex, "Failed to dispose RabbitMQ event consumer channel.");
                    }
                } finally {
                    _channelLock.Release();
                }
            }
        }
    }

    private async Task<bool> HandleMessageAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct) {
        var eventTypeName = ea.RoutingKey;
        var correlationId = ea.BasicProperties.CorrelationId;
        var body          = Encoding.UTF8.GetString(ea.Body.Span);

        var message = new MessageContext(MessageContextHeaders.Read(ea.BasicProperties.Headers));
        var runner = _services.GetRequiredService<IMessageExecutionScopeRunner>();
        return await runner.RunAsync(message, async (provider, token) => {
        var       subscriptions = provider.GetRequiredService<IRepository<SchemataEventSubscription>>();
        var       resolver      = new HandlerResolver(provider);
        var       registry      = provider.GetRequiredService<IEventTypeRegistry>();

        // Request replies settle on Messaging's reply queue, never here: the event consumer treats a
        // correlation id as ordinary event metadata and keeps matching subscriptions.

        // Routing-key -> registered Type. Unregistered names are poison messages.
        var eventType = registry.Resolve(eventTypeName);
        if (eventType is null) {
            _logger?.LogWarning(
                "Received message with unregistered routing key '{RoutingKey}'; routing to dead-letter.",
                eventTypeName);
            return false;
        }

        var correlation = EventCorrelationHeaders.Read(ea.BasicProperties.Headers);
        var matched     = new List<SchemataEventSubscription>();
        await foreach (var sub in subscriptions.ListMatchingAsync(eventTypeName, correlation, token)) {
            matched.Add(sub);
        }

        if (matched.Count == 0) {
            // ACK and drop orphan events. The queue is shared with other consumers and orphan
            // events are expected during rolling deploys.
            return true;
        }

        var context = provider.GetRequiredService<IEventDispatchContext>();
        context.SetSubscriptions(matched);

        var eventInstance = JsonSerializer.Deserialize(body, eventType, _json);
        if (eventInstance is null) {
            return false;
        }

        var method = typeof(HandlerResolver).GetMethods()
                                            .Single(candidate => candidate.Name == nameof(HandlerResolver.InvokeEventHandlersAsync)
                                                              && candidate.GetParameters().Length == 3);

        var genericMethod = method.MakeGenericMethod(eventType);

        var routing = registry.GetRouting(eventType);

        var eventForCtx = (IEvent)eventInstance;
        var eventCtx = new EventContext(eventForCtx, eventTypeName) {
            Payload       = body,
            CorrelationId = correlationId ?? Guid.NewGuid().ToString("n"),
            Correlation   = correlation,
        };

        await EventConsumption.RunAsync(provider, eventCtx, async () => {
            try {
                if (genericMethod.Invoke(resolver, [eventInstance, routing, token]) is Task task) await task;
            } catch (TargetInvocationException error) when (error.InnerException is not null) {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            }
            return true;
        }, provider.GetServices<IEventLifecycleObserver>(), token);

        return true;
        }, ct);
    }
}
