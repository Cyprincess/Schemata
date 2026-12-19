using System;
using System.Collections.Generic;
using System.Reflection;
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
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;

namespace Schemata.Messaging.RabbitMq.Runtime;

/// <summary>Serves requests arriving from the broker by invoking the locally registered handler.</summary>
/// <remarks>
///     Runs only when <see cref="RabbitMqRequestOptions.QueueName" /> is set: a process that only
///     sends requests needs no consumer.
/// </remarks>
internal sealed class RabbitMqRequestConsumerHost : BackgroundService
{
    private static readonly MethodInfo InvokeHandler =
        typeof(RabbitMqRequestConsumerHost).GetMethod(nameof(InvokeHandlerAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly SemaphoreSlim                            _channelLock = new(1, 1);
    private readonly IRabbitMqConnectionProvider              _connections;
    private readonly JsonSerializerOptions                    _json;
    private readonly ILogger<RabbitMqRequestConsumerHost>?    _logger;
    private readonly IOptions<RabbitMqRequestOptions>         _options;
    private readonly IMessageExecutionScopeRunner             _runner;
    private          IChannel?                                _channel;

    public RabbitMqRequestConsumerHost(
        IOptions<RabbitMqRequestOptions>       options,
        IRabbitMqConnectionProvider            connections,
        IMessageExecutionScopeRunner         runner,
        IOptions<JsonSerializerOptions>?       json   = null,
        ILogger<RabbitMqRequestConsumerHost>?  logger = null
    ) {
        _options     = options;
        _connections = connections;
        _runner      = runner;
        _json        = json?.Value ?? new JsonSerializerOptions();
        _logger      = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct) {
        var queue = _options.Value.QueueName;
        if (string.IsNullOrWhiteSpace(queue)) {
            return;
        }

        var initialDelay = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectInitialDelayMs));
        var maxDelay     = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectMaxDelayMs));
        if (maxDelay < initialDelay) {
            maxDelay = initialDelay;
        }

        var delay = initialDelay;
        while (!ct.IsCancellationRequested) {
            try {
                await RunSessionAsync(queue, () => delay = initialDelay, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                _logger?.LogWarning(ex, "RabbitMQ request consumer session ended; reconnecting in {DelayMs}ms.", (int)delay.TotalMilliseconds);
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

    private async Task RunSessionAsync(string queue, Action onConnected, CancellationToken ct) {
        using var sessionCts   = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var       sessionToken = sessionCts.Token;
        var       sessionEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IConnection?                         connection           = null;
        IChannel?                            channel              = null;
        AsyncEventingBasicConsumer?          consumer             = null;
        AsyncEventHandler<BasicDeliverEventArgs>? onReceived      = null;
        AsyncEventHandler<ConsumerEventArgs>? onUnregistered       = null;
        AsyncEventHandler<ShutdownEventArgs>? onChannelShutdown   = null;
        AsyncEventHandler<ShutdownEventArgs>? onConnectionShutdown = null;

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

            await _channelLock.WaitAsync(sessionToken);
            try {
                _channel = channel;
            } finally {
                _channelLock.Release();
            }

            var options = _options.Value;
            await channel.ExchangeDeclareAsync(options.ExchangeName, options.ExchangeType, true, cancellationToken: sessionToken);
            await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: sessionToken);

            foreach (var binding in options.Bindings.Values) {
                await channel.QueueBindAsync(queue, options.ExchangeName, binding.Name, cancellationToken: sessionToken);
            }

            await channel.BasicQosAsync(0, options.PrefetchCount, false, sessionToken);

            consumer = new AsyncEventingBasicConsumer(channel);
            onReceived = async (_, ea) => {
                var deliveryTag = ea.DeliveryTag;

                bool handled;
                try {
                    handled = await HandleAsync(ea, sessionToken);
                } catch (Exception ex) {
                    _logger?.LogError(ex, "Request {RoutingKey} handling failed.", ea.RoutingKey);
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
                    sessionEnded.TrySetException(new InvalidOperationException("RabbitMQ cancelled the request consumer."));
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

            await _channelLock.WaitAsync(CancellationToken.None);
            try {
                _channel = null;
            } finally {
                _channelLock.Release();
            }

            if (channel is not null) {
                try {
                    await channel.DisposeAsync();
                } catch (Exception ex) {
                    _logger?.LogDebug(ex, "Failed to dispose RabbitMQ request consumer channel.");
                }
            }
        }
    }

    private async Task<bool> HandleAsync(BasicDeliverEventArgs ea, CancellationToken ct) {
        var binding = _options.Value.Resolve(ea.RoutingKey);
        if (binding is null) {
            _logger?.LogWarning("No request binding registered for routing key {RoutingKey}.", ea.RoutingKey);
            return false;
        }

        object? result;
        try {
            var context = new MessageContext(MessageContextHeaders.Read(ea.BasicProperties.Headers));
            var invocation = await _runner.RunAsync(context, async (services, token) => {
            var body    = Encoding.UTF8.GetString(ea.Body.Span);
            var request = JsonSerializer.Deserialize(body, binding.Request, _json);
            if (request is null) {
                return (Result: (object?)null, Reply: false);
            }

            var invoke = InvokeHandler.MakeGenericMethod(binding.Request, binding.Response);
            if (invoke.Invoke(null, [services, request, token]) is not Task<object?> task) {
                throw new InvalidOperationException("The request handler did not return a task.");
            }
            return (Result: await task, Reply: true);
            }, ct);
            if (!invocation.Reply) return false;
            result = invocation.Result;
        } catch (Exception ex) {
            // Handler failures are returned to the caller through the error envelope.
            _logger?.LogError(ex, "Request {RoutingKey} failed.", ea.RoutingKey);
            await ReplyErrorAsync(ea, ex, ct);
            return false;
        }

        await ReplyAsync(ea, result, ct);
        return true;
    }

    private static async Task<object?> InvokeHandlerAsync<TRequest, TResponse>(
        IServiceProvider  services,
        object            request,
        CancellationToken ct
    )
        where TRequest : IRequest<TResponse> {
        // The consumer is a pipeline root whose job is LOCAL execution of the request it just
        // received: it must run the in-process advisor + handler pipeline, never the configured
        // outbound IRequestDispatcher. When AddRabbitMqRequestDispatcher is configured, that slot
        // resolves to RabbitMqRequestDispatcher (the outbound sender) via TryAddScoped, which would
        // republish this very delivery back onto the same routing key instead of handling it.
        // InProcessRequestDispatcher is registered by its concrete type — independent of whichever
        // implementation owns the IRequestDispatcher/ICommandDispatcher/IQueryDispatcher slots — by
        // every module capability extension that owns a request handler (AddSchemataFlow,
        // AddSchemataInsight, AddSchemataResources, AddSchemataScheduling), so resolving it directly
        // reaches the local pipeline regardless of what RabbitMq registered for outbound sends.
        var dispatcher = services.GetRequiredService<InProcessRequestDispatcher>();
        return await dispatcher.SendAsync<TRequest, TResponse>((TRequest)request, ct);
    }

    private async Task ReplyAsync(BasicDeliverEventArgs ea, object? result, CancellationToken ct) {
        var replyTo = ea.BasicProperties.ReplyTo;
        if (string.IsNullOrEmpty(replyTo)) {
            return;
        }

        var props = new BasicProperties {
            ContentType   = "application/json",
            CorrelationId = ea.BasicProperties.CorrelationId,
        };

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, _json));

        // Replies go through the default exchange straight to the caller's exclusive reply queue.
        await _channelLock.WaitAsync(ct);
        try {
            if (_channel is not { } channel) {
                return;
            }

            await channel.BasicPublishAsync(string.Empty, replyTo, true, props, body, ct);
        } finally {
            _channelLock.Release();
        }
    }

    private async Task ReplyErrorAsync(BasicDeliverEventArgs ea, Exception ex, CancellationToken ct) {
        var replyTo = ea.BasicProperties.ReplyTo;
        if (string.IsNullOrEmpty(replyTo)) {
            return;
        }

        var props = new BasicProperties {
            ContentType   = "application/json",
            CorrelationId = ea.BasicProperties.CorrelationId,
            Headers       = new Dictionary<string, object?> { [RequestErrorHeaders.RemoteError] = true },
        };

        // Only the stable reason code crosses the wire; the server's exception details must not
        // leak to the caller.
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new RemoteRequestError(ex is OperationCanceledException ? "cancelled" : "internal"), _json));

        await _channelLock.WaitAsync(ct);
        try {
            if (_channel is not { } channel) {
                return;
            }

            await channel.BasicPublishAsync(string.Empty, replyTo, true, props, body, ct);
        } finally {
            _channelLock.Release();
        }
    }
}
