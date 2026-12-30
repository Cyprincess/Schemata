using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Schemata.Transport.RabbitMq;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>
///     Serves protected unary requests arriving from RabbitMQ by verifying the envelope,
///     restoring the message scope and caller identity, invoking <see cref="RequestContract.InvokeAsync" />,
///     and publishing a protected Direct Reply-To response after scope disposal.
/// </summary>
/// <remarks>
///     Runs only when <see cref="RabbitMqRequestOptions.QueueName" /> is set: a process that only
///     sends requests needs no consumer.
/// </remarks>
internal sealed class RabbitMqRequestConsumerHost : BackgroundService
{
    private const string DirectReplyToPrefix = "amq.rabbitmq.reply-to.";
    private const string BinaryContentType   = "application/octet-stream";

    private readonly IRabbitMqConnectionProvider           _connections;
    private readonly RequestContracts                      _contracts;
    private readonly ILogger<RabbitMqRequestConsumerHost>? _logger;
    private readonly IOptions<RabbitMqRequestOptions>      _options;
    private readonly IMessageExecutionScopeRunner          _runner;
    private readonly IServiceProvider                      _root;
    private readonly TimeProvider                          _clock;

    public RabbitMqRequestConsumerHost(
        IOptions<RabbitMqRequestOptions>      options,
        IRabbitMqConnectionProvider           connections,
        IMessageExecutionScopeRunner          runner,
        RequestContracts                      contracts,
        IServiceProvider                      root,
        TimeProvider?                         clock  = null,
        ILogger<RabbitMqRequestConsumerHost>? logger = null
    ) {
        _options     = options     ?? throw new ArgumentNullException(nameof(options));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _runner      = runner      ?? throw new ArgumentNullException(nameof(runner));
        _contracts   = contracts   ?? throw new ArgumentNullException(nameof(contracts));
        _root        = root        ?? throw new ArgumentNullException(nameof(root));
        _clock       = clock       ?? TimeProvider.System;
        _logger      = logger;
    }

    public override async Task StopAsync(CancellationToken ct) {
        await base.StopAsync(ct);
        ct.ThrowIfCancellationRequested();
    }

    protected override async Task ExecuteAsync(CancellationToken ct) {
        var queue = _options.Value.QueueName;
        if (string.IsNullOrWhiteSpace(queue)) {
            return;
        }

        var protection      = _root.GetRequiredService<RequestProtection>();
        var boundContracts  = ResolveBoundContracts();
        var initialDelay    = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectInitialDelayMs));
        var maxDelay        = TimeSpan.FromMilliseconds(Math.Max(1, _options.Value.ReconnectMaxDelayMs));
        if (maxDelay < initialDelay) {
            maxDelay = initialDelay;
        }

        var delay = initialDelay;
        var retired = new List<Task>();
        try {
            while (!ct.IsCancellationRequested) {
                try {
                    await RunSessionAsync(queue, boundContracts, protection, () => delay = initialDelay, retired, ct);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    _logger?.LogWarning(
                        "RabbitMQ request consumer session ended with {ErrorType}; reconnecting in {DelayMs}ms.",
                        ex.GetType().Name,
                        (int)delay.TotalMilliseconds);
                }

                if (ct.IsCancellationRequested) {
                    break;
                }

                try {
                    await Task.Delay(delay, _clock, ct);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    break;
                }

                var nextMs = Math.Min(delay.TotalMilliseconds * 2, maxDelay.TotalMilliseconds);
                delay = TimeSpan.FromMilliseconds(nextMs);
            }
        } finally {
            await Task.WhenAll(retired);
        }
    }

    private Dictionary<string, RequestContract> ResolveBoundContracts() {
        var configured = _options.Value.ConsumerContracts;
        var map        = new Dictionary<string, RequestContract>(StringComparer.Ordinal);
        if (configured.Count == 0) {
            foreach (var contract in _contracts.All) {
                map[contract.Name] = contract;
            }

            return map;
        }

        foreach (var name in configured) {
            var contract = _contracts.Require(name);
            map[contract.Name] = contract;
        }

        return map;
    }

    private async Task RunSessionAsync(
        string                              queue,
        Dictionary<string, RequestContract> boundContracts,
        RequestProtection                   protection,
        Action                              onConnected,
        List<Task>                          retired,
        CancellationToken                   ct
    ) {
        var sessionCts   = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sessionToken = sessionCts.Token;
        var sessionEnded = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        IConnection?                              connection           = null;
        IChannel?                                 channel              = null;
        ConsumerGeneration?                       generation           = null;
        AsyncEventingBasicConsumer?               consumer             = null;
        AsyncEventHandler<BasicDeliverEventArgs>? onReceived           = null;
        AsyncEventHandler<ConsumerEventArgs>?     onUnregistered       = null;
        AsyncEventHandler<ShutdownEventArgs>?     onChannelShutdown    = null;
        AsyncEventHandler<ShutdownEventArgs>?     onConnectionShutdown = null;

        try {
            connection = await _connections.GetConnectionAsync(sessionToken);
            channel    = await connection.CreateChannelAsync(cancellationToken: sessionToken);
            generation = new ConsumerGeneration(channel, sessionCts, sessionEnded, _logger);

            var currentGen = generation;
            onConnectionShutdown = (_, _) => {
                currentGen.Terminate("connection_closed");
                return Task.CompletedTask;
            };
            connection.ConnectionShutdownAsync += onConnectionShutdown;

            onChannelShutdown = (_, _) => {
                currentGen.Terminate("channel_closed");
                return Task.CompletedTask;
            };
            channel.ChannelShutdownAsync += onChannelShutdown;

            var options = _options.Value;
            await channel.ExchangeDeclareAsync(options.ExchangeName, options.ExchangeType, true, cancellationToken: sessionToken);
            await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: sessionToken);

            foreach (var contract in boundContracts.Values) {
                await channel.QueueBindAsync(queue, options.ExchangeName, contract.Name, cancellationToken: sessionToken);
            }

            await channel.BasicQosAsync(0, options.PrefetchCount, false, sessionToken);

            consumer = new AsyncEventingBasicConsumer(channel);
            onReceived = async (_, ea) => {
                await ProcessDeliveryAsync(currentGen, boundContracts, protection, ea);
            };
            consumer.ReceivedAsync += onReceived;

            onUnregistered = (_, _) => {
                if (!ct.IsCancellationRequested) {
                    currentGen.Terminate("consumer_cancelled");
                }

                return Task.CompletedTask;
            };
            consumer.UnregisteredAsync += onUnregistered;

            await channel.BasicConsumeAsync(queue, false, consumer, sessionToken);
            onConnected();

            var reason = await sessionEnded.Task.WaitAsync(ct);
            throw new InvalidOperationException($"RabbitMQ request consumer session terminated ({reason}).");
        } finally {
            generation?.Close();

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

            if (generation is not null) {
                retired.RemoveAll(static task => task.IsCompletedSuccessfully);
                var cleanup = DisposeGenerationAsync(generation);
                if (!cleanup.IsCompletedSuccessfully) {
                    retired.Add(cleanup);
                }
            } else {
                if (channel is not null) {
                    await DisposeChannelQuietlyAsync(channel);
                }

                sessionCts.Dispose();
            }
        }
    }

    private async Task DisposeGenerationAsync(ConsumerGeneration generation) {
        await generation.Drained;
        await DisposeChannelQuietlyAsync(generation.Channel);
        generation.DisposeResources();
    }

    private async ValueTask DisposeChannelQuietlyAsync(IChannel channel) {
        try {
            await channel.DisposeAsync();
        } catch (Exception ex) {
            _logger?.LogDebug("Failed to dispose RabbitMQ request consumer channel ({ErrorType}).", ex.GetType().Name);
        }
    }

    private async Task ProcessDeliveryAsync(
        ConsumerGeneration                  generation,
        Dictionary<string, RequestContract> boundContracts,
        RequestProtection                   protection,
        BasicDeliverEventArgs               ea
    ) {
        if (!generation.TryEnter()) {
            return;
        }

        try {
            var deliveryTag = ea.DeliveryTag;
            var rawBody     = ea.Body.ToArray();

            if (!TryValidateInbound(ea, rawBody, boundContracts, protection, out var contract, out var replyTo, out var envelope)) {
                _logger?.LogWarning("Rejected invalid inbound dispatch frame.");
                await generation.TryNackAsync(deliveryTag);
                return;
            }

            var remaining = envelope.Deadline - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) {
                _logger?.LogWarning(
                    "Rejected expired inbound request {Contract} ({CorrelationId}).",
                    contract.Name,
                    envelope.CorrelationId);
                await generation.TryNackAsync(deliveryTag);
                return;
            }

            using var deadlineCts = new CancellationTokenSource(remaining, _clock);
            using var workCts     = CancellationTokenSource.CreateLinkedTokenSource(generation.Token, deadlineCts.Token);

            var             businessInvoked          = false;
            var             businessSucceeded        = false;
            RequestFailure? projectedFailure         = null;
            Exception?      originalScopeError       = null;

            ReplyEnvelope? replyToSend  = null;
            var            ackOnPublish = false;

            try {
                var encodedBody = await _runner.RunAsync(envelope.Context, async (scope, token) => {
                    if (envelope.Deadline <= _clock.GetUtcNow()) {
                        throw new ExpiredBeforePipelineException();
                    }

                    var principal = envelope.Caller?.Restore();
                    var request   = contract.DecodeRequest(envelope.Body, principal, scope);

                    if (envelope.Deadline <= _clock.GetUtcNow()) {
                        throw new ExpiredBeforePipelineException();
                    }

                    object? result;
                    try {
                        businessInvoked   = true;
                        result            = await contract.InvokeAsync(request, scope, token);
                        businessSucceeded = true;
                    } catch (Exception ex) {
                        originalScopeError = ex;
                        projectedFailure   = DefaultRequestFailureCodec.Project(ex, scope);
                        throw;
                    }

                    return contract.EncodeResponse(result, scope);
                }, workCts.Token);

                replyToSend = new ReplyEnvelope(
                    envelope.Contract,
                    envelope.CorrelationId,
                    envelope.Deadline,
                    new ReplyValue(encodedBody),
                    null);
                ackOnPublish = true;
            } catch (ExpiredBeforePipelineException) {
                _logger?.LogWarning(
                    "Dropped request {Contract} ({CorrelationId}) expired during scope restoration.",
                    contract.Name,
                    envelope.CorrelationId);
                await generation.TryNackAsync(deliveryTag);
                return;
            } catch (Exception ex) {
                RequestFailure wireFailure;
                string         outcomeCategory;

                if (businessSucceeded) {
                    // Response encoding or scope disposal failed AFTER business execution succeeded.
                    wireFailure     = DefaultRequestFailureCodec.UnknownFailure;
                    outcomeCategory = RequestFailureKinds.Unknown;
                    ackOnPublish    = false;
                } else if (originalScopeError is not null && projectedFailure is not null) {
                    if (ReferenceEquals(ex, originalScopeError)) {
                        // Scope exited cleanly without adding a disposal/cleanup failure.
                        wireFailure     = projectedFailure;
                        outcomeCategory = projectedFailure.Kind;
                        ackOnPublish    = projectedFailure.Kind == RequestFailureKinds.Domain;
                    } else {
                        // Scope disposal added or combined a cleanup error on top of business failure.
                        wireFailure     = DefaultRequestFailureCodec.UnknownFailure;
                        outcomeCategory = RequestFailureKinds.Unknown;
                        ackOnPublish    = false;
                    }
                } else if (ex is OperationCanceledException) {
                    wireFailure     = DefaultRequestFailureCodec.CancelledFailure;
                    outcomeCategory = RequestFailureKinds.Cancelled;
                    ackOnPublish    = false;
                } else if (!businessInvoked && ex is InvalidDataException or JsonException) {
                    // Malformed domain body inside a verified envelope before entering pipeline.
                    wireFailure     = DefaultRequestFailureCodec.InternalFailure;
                    outcomeCategory = RequestFailureKinds.Internal;
                    ackOnPublish    = false;
                } else {
                    wireFailure     = DefaultRequestFailureCodec.InternalFailure;
                    outcomeCategory = RequestFailureKinds.Internal;
                    ackOnPublish    = false;
                }

                _logger?.LogError(
                    "Request {Contract} ({CorrelationId}) failed with outcome {Outcome} ({ErrorType}).",
                    contract.Name,
                    envelope.CorrelationId,
                    outcomeCategory,
                    ex.GetType().Name);

                replyToSend = new ReplyEnvelope(
                    envelope.Contract,
                    envelope.CorrelationId,
                    envelope.Deadline,
                    null,
                    wireFailure);
            }

            if (replyToSend is null) {
                await generation.TryNackAsync(deliveryTag);
                return;
            }

            byte[] protectedReply;
            try {
                protectedReply = protection.ProtectReply(replyToSend);
            } catch (Exception ex) {
                _logger?.LogError(
                    "Failed to protect reply for {Contract} ({CorrelationId}) ({ErrorType}).",
                    contract.Name,
                    envelope.CorrelationId,
                    ex.GetType().Name);
                await generation.TryNackAsync(deliveryTag);
                return;
            }

            var published = await generation.TryPublishReplyAsync(replyTo, replyToSend.CorrelationId, protectedReply);
            if (!published) {
                _logger?.LogError(
                    "Reply publish failed for {Contract} ({CorrelationId}).",
                    contract.Name,
                    envelope.CorrelationId);
                await generation.TryNackAsync(deliveryTag);
                return;
            }

            if (ackOnPublish) {
                await generation.AckOrTerminateAsync(deliveryTag);
            } else {
                await generation.TryNackAsync(deliveryTag);
            }
        } finally {
            generation.Exit();
        }
    }

    private static bool TryValidateInbound(
        BasicDeliverEventArgs               ea,
        byte[]                              rawBody,
        Dictionary<string, RequestContract> boundContracts,
        RequestProtection                   protection,
        [NotNullWhen(true)] out RequestContract? contract,
        [NotNullWhen(true)] out string?          replyTo,
        [NotNullWhen(true)] out RequestEnvelope? envelope
    ) {
        contract = null;
        replyTo  = null;
        envelope = null;

        if (string.IsNullOrEmpty(ea.RoutingKey)
         || !boundContracts.TryGetValue(ea.RoutingKey, out var resolved)) {
            return false;
        }

        if (ea.BasicProperties.CorrelationId is not { Length: > 0 } correlationId) {
            return false;
        }

        if (ea.BasicProperties.ReplyTo is not { } reply
         || reply.Length <= DirectReplyToPrefix.Length
         || !reply.StartsWith(DirectReplyToPrefix, StringComparison.Ordinal)) {
            return false;
        }

        if (!string.Equals(ea.BasicProperties.ContentType, BinaryContentType, StringComparison.Ordinal)) {
            return false;
        }

        try {
            envelope = protection.OpenRequest(rawBody, resolved.Name, correlationId);
        } catch (CryptographicException) {
            return false;
        } catch (InvalidDataException) {
            return false;
        }

        contract = resolved;
        replyTo  = reply;
        return true;
    }

    private sealed class ExpiredBeforePipelineException : Exception;

    private sealed class ConsumerGeneration(
        IChannel                               channel,
        CancellationTokenSource                sessionCts,
        TaskCompletionSource<string>           sessionEnded,
        ILogger<RabbitMqRequestConsumerHost>? logger
    )
    {
        private readonly object               _stateGate = new();
        private readonly SemaphoreSlim        _channelLock = new(1, 1);
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int  _inFlight = 1; // 1 represents the active generation anchor released on Close().
        private bool _closed;
        private int  _resourcesDisposed;

        public CancellationToken Token => sessionCts.Token;

        public IChannel Channel => channel;

        public Task Drained => _drained.Task;

        public bool IsClosed {
            get {
                lock (_stateGate) {
                    return _closed;
                }
            }
        }

        public bool TryEnter() {
            lock (_stateGate) {
                if (_closed) {
                    return false;
                }

                _inFlight++;
                return true;
            }
        }

        public void Exit() {
            int remaining;
            lock (_stateGate) {
                remaining = --_inFlight;
            }

            if (remaining == 0) {
                _drained.TrySetResult();
            }
        }

        public void Close() {
            lock (_stateGate) {
                if (_closed) return;
                _closed = true;
            }

            try {
                sessionCts.Cancel();
            } catch (AggregateException ex) {
                logger?.LogWarning("RabbitMQ consumer cancellation callbacks failed ({ErrorType}).", ex.GetType().Name);
            } finally {
                Exit();
            }
        }

        public void Terminate(string reason) {
            Close();
            sessionEnded.TrySetResult(reason);
        }

        public async Task<bool> TryPublishReplyAsync(string replyTo, string correlationId, byte[] body) {
            if (IsClosed) {
                return false;
            }

            try {
                await _channelLock.WaitAsync(Token);
            } catch (OperationCanceledException) {
                return false;
            } catch (ObjectDisposedException) {
                return false;
            }

            try {
                if (IsClosed) {
                    return false;
                }

                var props = new BasicProperties {
                    CorrelationId = correlationId,
                    ContentType   = BinaryContentType,
                };
                await channel.BasicPublishAsync(string.Empty, replyTo, false, props, body, Token);
                return true;
            } catch (Exception) {
                return false;
            } finally {
                _channelLock.Release();
            }
        }

        public async Task AckOrTerminateAsync(ulong deliveryTag) {
            if (IsClosed) {
                return;
            }

            try {
                await _channelLock.WaitAsync(Token);
            } catch (OperationCanceledException) {
                return;
            } catch (ObjectDisposedException) {
                return;
            }

            try {
                if (IsClosed) {
                    return;
                }

                await channel.BasicAckAsync(deliveryTag, false, Token);
            } catch (Exception) {
                Terminate("ack_failed");
            } finally {
                _channelLock.Release();
            }
        }

        public async Task TryNackAsync(ulong deliveryTag) {
            if (IsClosed) {
                return;
            }

            try {
                await _channelLock.WaitAsync(Token);
            } catch (OperationCanceledException) {
                return;
            } catch (ObjectDisposedException) {
                return;
            }

            try {
                if (IsClosed) {
                    return;
                }

                await channel.BasicNackAsync(deliveryTag, false, false, Token);
            } catch (Exception) {
                Terminate("nack_failed");
            } finally {
                _channelLock.Release();
            }
        }

        public void DisposeResources() {
            if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0) {
                return;
            }

            _channelLock.Dispose();
            sessionCts.Dispose();
        }
    }
}
