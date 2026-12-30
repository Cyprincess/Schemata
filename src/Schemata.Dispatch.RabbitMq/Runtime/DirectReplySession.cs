using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Schemata.Transport.RabbitMq;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>
///     Manages bounded, single-channel RabbitMQ Direct Reply-To (<c>amq.rabbitmq.reply-to</c>)
///     request/reply exchanges with generation-scoped lifetime, publisher confirms, mandatory-return
///     correlation, and cryptographic envelope verification.
/// </summary>
internal sealed class DirectReplySession : IAsyncDisposable
{
    internal const string DirectReplyTo = "amq.rabbitmq.reply-to";

    private readonly IOptions<RabbitMqRequestOptions> _options;
    private readonly IRabbitMqConnectionProvider      _connections;
    private readonly RequestProtection                _protection;
    private readonly TimeProvider                     _clock;
    private readonly ILogger<DirectReplySession>?     _logger;
    private readonly int                              _maxInFlight;
    private readonly SemaphoreSlim                    _initLock = new(1, 1);
    private readonly object                           _lifecycleGate = new();
    private readonly CancellationTokenSource          _shutdown = new();
    private readonly HashSet<Task>                    _retiring = [];

    private Generation? _current;
    private int _activeCalls;
    private TaskCompletionSource? _callsDrained;
    private TaskCompletionSource? _disposal;

    public DirectReplySession(
        IOptions<RabbitMqRequestOptions> options,
        IRabbitMqConnectionProvider      connections,
        RequestProtection                protection,
        TimeProvider?                    clock  = null,
        ILogger<DirectReplySession>?     logger = null
    ) {
        _options     = options     ?? throw new ArgumentNullException(nameof(options));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _protection  = protection  ?? throw new ArgumentNullException(nameof(protection));
        _clock       = clock       ?? TimeProvider.System;
        _logger      = logger;

        var maxInFlight = _options.Value.MaxInFlight;
        if (maxInFlight <= 0) {
            throw new ArgumentOutOfRangeException(nameof(options), "RabbitMqRequestOptions.MaxInFlight must be positive.");
        }

        _maxInFlight = maxInFlight;
    }

    public ValueTask DisposeAsync() {
        TaskCompletionSource disposal;
        TaskCompletionSource? retirement;
        Generation? active;
        Task callsDrained;
        lock (_lifecycleGate) {
            if (_disposal is { } existing) {
                return new ValueTask(existing.Task);
            }

            disposal = _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            callsDrained = _activeCalls == 0
                ? Task.CompletedTask
                : (_callsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            active = _current;
            retirement = active is null ? null : RegisterRetirementLocked(active);
        }

        _ = DisposeAsync(disposal, callsDrained, active, retirement);
        return new ValueTask(disposal.Task);
    }

    private async Task DisposeAsync(
        TaskCompletionSource disposal, Task callsDrained, Generation? active, TaskCompletionSource? retirement
    ) {
        try {
            Cancel(_shutdown);
            if (active is not null && retirement is not null) {
                StartRetirement(active, retirement, "RabbitMQ request session was disposed.");
            }

            await callsDrained;
            Task cleanup;
            lock (_lifecycleGate) {
                cleanup = Task.WhenAll(_retiring);
            }
            await cleanup;

            _initLock.Dispose();
            _shutdown.Dispose();
            disposal.SetResult();
        } catch (Exception ex) {
            disposal.SetException(ex);
        }
    }

    public async Task<ReplyEnvelope> ExchangeAsync(
        RequestContract  contract,
        JsonElement      body,
        RequestIdentity? caller,
        MessageContext?  context,
        DateTimeOffset   deadline,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(contract);
        ct.ThrowIfCancellationRequested();

        var initialRemaining = deadline - _clock.GetUtcNow();
        if (initialRemaining <= TimeSpan.Zero) {
            throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request deadline expired before send.");
        }

        lock (_lifecycleGate) {
            if (_disposal is not null) {
                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request session is disposed.");
            }

            if (_activeCalls == _maxInFlight) {
                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request concurrency limit reached.");
            }

            _activeCalls++;
        }

        Generation? generation = null;
        PendingCall? call = null;
        CancellationTokenSource? deadlineCts = null;
        CancellationTokenSource? publishCts = null;
        CancellationTokenRegistration callerCancellation = default;
        CancellationTokenRegistration expiration = default;
        var publishing = false;

        try {
            deadlineCts = new CancellationTokenSource(initialRemaining, _clock);
            generation = await EnsureGenerationAsync(deadline, ct, deadlineCts.Token);

            // Retirement settles the waiter before it cancels the generation's publications.
            publishCts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadlineCts.Token, generation.ShutdownToken);

            try {
                await generation.WriteLock.WaitAsync(publishCts.Token);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw new OperationCanceledException(ct);
            } catch (OperationCanceledException ex) {
                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request was stopped before write.", ex);
            }

            try {
                ct.ThrowIfCancellationRequested();

                var remaining = deadline - _clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) {
                    throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request deadline expired before publish.");
                }

                var id = Guid.NewGuid().ToString("n");
                byte[] bytes;
                try {
                    var message = new RequestEnvelope(contract.Name, id, deadline, context, caller, body);
                    bytes       = _protection.ProtectRequest(message);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    throw new RequestDispatchException(DispatchOutcome.NotSent, "Failed to protect dispatch request.", ex);
                }

                ct.ThrowIfCancellationRequested();

                var pending = new PendingCall(id, contract.Name, deadline);
                if (!generation.TryBeginPublish(pending)) {
                    throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ channel closed before publish.");
                }

                call = pending;
                // These callbacks run before the earlier registrations that cancel the publisher.
                callerCancellation = ct.Register(() => pending.Waiter.TrySetCanceled(ct));
                expiration = deadlineCts.Token.Register(pending.Expire);

                var properties = new BasicProperties {
                    ContentType   = "application/octet-stream",
                    DeliveryMode  = DeliveryModes.Persistent,
                    ReplyTo       = DirectReplyTo,
                    CorrelationId = id,
                };

                try {
                    var publish = generation.Channel.BasicPublishAsync(
                        _options.Value.ExchangeName,
                        contract.Name,
                        mandatory: true,
                        basicProperties: properties,
                        body: bytes,
                        cancellationToken: publishCts.Token);

                    if (publish.IsCompleted) {
                        await publish;
                    } else {
                        publishing = true;
                        _ = CompletePublicationAsync(publish, generation, pending, deadlineCts, publishCts);
                    }
                } catch (Exception ex) {
                    FailPublication(pending, ex);
                }
            } finally {
                if (!publishing) {
                    generation.WriteLock.Release();
                }
            }

            return await call.Waiter.Task;
        } finally {
            callerCancellation.Unregister();
            expiration.Unregister();
            if (generation is not null && call is not null) {
                generation.Pending.TryRemove(call.Id, out _);
            }

            if (!publishing || call is not null && call.ReleaseExchangeOwner()) {
                CompleteExchange(generation, deadlineCts, publishCts);
            }
        }
    }

    private async Task CompletePublicationAsync(
        ValueTask publish, Generation generation, PendingCall call,
        CancellationTokenSource deadlineCts, CancellationTokenSource publishCts
    ) {
        try {
            await publish;
        } catch (Exception ex) {
            FailPublication(call, ex);
        } finally {
            generation.WriteLock.Release();
            if (call.ReleaseExchangeOwner()) {
                CompleteExchange(generation, deadlineCts, publishCts);
            }
        }
    }

    private void FailPublication(PendingCall call, Exception error) {
        if (!call.Waiter.Task.IsCompleted && call.Waiter.TrySetException(error is PublishException { IsReturn: true }
                ? new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ returned the request as unroutable.", error)
                : new RequestDispatchException(DispatchOutcome.Unknown, "RabbitMQ publish confirmation did not complete.", error))) {
            return;
        }

        _logger?.LogDebug("RabbitMQ publish ended after the request settled ({ErrorType}).", error.GetType().Name);
    }

    private void CompleteExchange(
        Generation? generation, CancellationTokenSource? deadlineCts, CancellationTokenSource? publishCts
    ) {
        publishCts?.Dispose();
        deadlineCts?.Dispose();
        generation?.Exit();
        lock (_lifecycleGate) {
            if (--_activeCalls == 0) {
                _callsDrained?.TrySetResult();
            }
        }
    }

    private async Task<Generation> EnsureGenerationAsync(
        DateTimeOffset    deadline,
        CancellationToken callerCt,
        CancellationToken deadlineCt
    ) {
        if (Volatile.Read(ref _current) is { } fast && fast.TryEnter()) {
            return fast;
        }

        using var setup = CancellationTokenSource.CreateLinkedTokenSource(callerCt, deadlineCt, _shutdown.Token);
        var linkedCt = setup.Token;

        try {
            await _initLock.WaitAsync(linkedCt);
        } catch (OperationCanceledException) when (callerCt.IsCancellationRequested) {
            throw new OperationCanceledException(callerCt);
        } catch (OperationCanceledException ex) {
            throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ session setup timed out.", ex);
        }

        try {
            callerCt.ThrowIfCancellationRequested();

            if (_shutdown.IsCancellationRequested) {
                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request session is disposed.");
            }

            if (deadline - _clock.GetUtcNow() <= TimeSpan.Zero) {
                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ request deadline expired before session setup.");
            }

            if (Volatile.Read(ref _current) is { } existing) {
                if (existing.TryEnter()) {
                    return existing;
                }

                BeginRetire(existing, "RabbitMQ channel closed.");
            }

            IConnection? connection = null;
            IChannel?    channel    = null;
            Generation?  created    = null;
            try {
                connection = await _connections.GetConnectionAsync(linkedCt);
                channel    = await connection.CreateChannelAsync(
                    new CreateChannelOptions(
                        publisherConfirmationsEnabled: true,
                        publisherConfirmationTrackingEnabled: true),
                    linkedCt);

                var consumer = new AsyncEventingBasicConsumer(channel);
                created = new Generation(
                    connection,
                    channel,
                    consumer,
                    _protection,
                    BeginRetire);
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(linkedCt, created.ShutdownToken);

                // Attach all callbacks BEFORE declaring the exchange and starting consumption.
                consumer.ReceivedAsync           += created.ReceiveAsync;
                consumer.UnregisteredAsync       += created.OnUnregisteredAsync;
                channel.ChannelShutdownAsync     += created.OnChannelShutdownAsync;
                channel.BasicReturnAsync         += created.OnBasicReturnAsync;
                connection.ConnectionShutdownAsync += created.OnConnectionShutdownAsync;

                var opts = _options.Value;
                await channel.ExchangeDeclareAsync(
                    opts.ExchangeName,
                    opts.ExchangeType,
                    durable: true,
                    cancellationToken: startup.Token);

                await channel.BasicConsumeAsync(
                    DirectReplyTo,
                    autoAck: true,
                    consumer: consumer,
                    cancellationToken: startup.Token);

                callerCt.ThrowIfCancellationRequested();
                lock (_lifecycleGate) {
                    if (_disposal is not null || startup.IsCancellationRequested || !created.TryEnter()) {
                        throw new RequestDispatchException(
                            DispatchOutcome.NotSent,
                            "RabbitMQ direct reply consumer closed or expired during startup.");
                    }

                    Volatile.Write(ref _current, created);
                    return created;
                }
            } catch (OperationCanceledException) when (callerCt.IsCancellationRequested) {
                if (created is not null) {
                    BeginRetire(created, "RabbitMQ session setup was cancelled.");
                } else if (channel is not null) {
                    await DisposeChannelQuietlyAsync(channel);
                }

                throw new OperationCanceledException(callerCt);
            } catch (RequestDispatchException) {
                if (created is not null) {
                    BeginRetire(created, "RabbitMQ session startup failed.");
                } else if (channel is not null) {
                    await DisposeChannelQuietlyAsync(channel);
                }

                throw;
            } catch (Exception ex) {
                if (created is not null) {
                    BeginRetire(created, "RabbitMQ session startup failed.");
                } else if (channel is not null) {
                    await DisposeChannelQuietlyAsync(channel);
                }

                throw new RequestDispatchException(DispatchOutcome.NotSent, "RabbitMQ session setup failed.", ex);
            } finally {
                created?.Exit();
            }
        } finally {
            _initLock.Release();
        }
    }

    private void BeginRetire(Generation generation, string reason) {
        TaskCompletionSource? retirement;
        lock (_lifecycleGate) {
            retirement = RegisterRetirementLocked(generation);
        }

        if (retirement is not null) {
            StartRetirement(generation, retirement, reason);
        }
    }

    private TaskCompletionSource? RegisterRetirementLocked(Generation generation) {
        if (!generation.TryMarkRetired()) {
            return null;
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retiring.Add(done.Task);
        if (ReferenceEquals(_current, generation)) {
            Volatile.Write(ref _current, null);
        }
        return done;
    }

    private void StartRetirement(Generation generation, TaskCompletionSource done, string reason) {
        generation.FailPending(reason);
        Cancel(generation.Shutdown);
        generation.Exit();
        _ = RunCleanupAsync(generation, done);
    }

    private async Task RunCleanupAsync(Generation generation, TaskCompletionSource done) {
        try {
            await generation.Drained;
            generation.DetachCallbacks();
            await DisposeChannelQuietlyAsync(generation.Channel);
            generation.DisposeResources();
        } catch (Exception ex) {
            _logger?.LogWarning("RabbitMQ direct reply generation cleanup failed ({ErrorType}).", ex.GetType().Name);
        } finally {
            lock (_lifecycleGate) {
                done.SetResult();
                _retiring.Remove(done.Task);
            }
        }
    }

    private void Cancel(CancellationTokenSource source) {
        try {
            source.Cancel();
        } catch (AggregateException ex) {
            _logger?.LogWarning("RabbitMQ cancellation callbacks failed ({ErrorType}).", ex.GetType().Name);
        }
    }

    private async ValueTask DisposeChannelQuietlyAsync(IChannel channel) {
        try {
            await channel.DisposeAsync();
        } catch (Exception ex) {
            _logger?.LogDebug(ex, "Failed to dispose RabbitMQ direct reply channel.");
        }
    }

    private sealed class PendingCall(string id, string name, DateTimeOffset deadline)
    {
        // Only asynchronous publishes use the shared lease: the waiter and publisher each release once.
        private int _exchangeOwners = 2;

        public string Id { get; } = id;

        public string Name { get; } = name;

        public DateTimeOffset Deadline { get; } = deadline;

        public TaskCompletionSource<ReplyEnvelope> Waiter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Expire() => Waiter.TrySetException(new RequestDispatchException(
            DispatchOutcome.Unknown, "RabbitMQ request did not receive a trusted reply before the deadline."));

        public bool ReleaseExchangeOwner() => Interlocked.Decrement(ref _exchangeOwners) == 0;
    }

    private sealed class Generation
    {
        private readonly object                                  _stateGate = new();
        private readonly RequestProtection                       _protection;
        private readonly Action<Generation, string>              _onRetired;
        private readonly TaskCompletionSource                    _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int  _inFlight = 2; // Startup owns one reference and retirement releases the other.
        private bool _retired;

        public Generation(
            IConnection                connection,
            IChannel                   channel,
            AsyncEventingBasicConsumer consumer,
            RequestProtection          protection,
            Action<Generation, string> onRetired
        ) {
            Connection  = connection;
            Channel     = channel;
            Consumer    = consumer;
            _protection = protection;
            _onRetired  = onRetired;
        }

        public IConnection Connection { get; }

        public IChannel Channel { get; }

        public AsyncEventingBasicConsumer Consumer { get; }

        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public ConcurrentDictionary<string, PendingCall> Pending { get; } = new(StringComparer.Ordinal);

        public CancellationTokenSource Shutdown { get; } = new();

        public CancellationToken ShutdownToken => Shutdown.Token;

        public Task Drained => _drained.Task;

        public bool TryMarkRetired() {
            lock (_stateGate) {
                if (_retired) return false;
                _retired = true;
                return true;
            }
        }

        public bool TryEnter() {
            lock (_stateGate) {
                if (_retired || !Channel.IsOpen) {
                    return false;
                }

                _inFlight++;
                return true;
            }
        }

        public void Exit() {
            var remaining = 0;
            lock (_stateGate) {
                remaining = --_inFlight;
            }

            if (remaining == 0) {
                _drained.TrySetResult();
            }
        }

        public bool TryBeginPublish(PendingCall call) {
            lock (_stateGate) {
                if (_retired || !Channel.IsOpen) {
                    return false;
                }

                Pending[call.Id] = call;
                return true;
            }
        }

        public void FailPending(string reason) {
            foreach (var pair in Pending) {
                pair.Value.Waiter.TrySetException(new RequestDispatchException(DispatchOutcome.Unknown, reason));
            }
        }

        public Task ReceiveAsync(object sender, BasicDeliverEventArgs ea) {
            if (ea.BasicProperties.CorrelationId is not { Length: > 0 } id
             || !Pending.TryGetValue(id, out var call)) {
                return Task.CompletedTask;
            }

            ReplyEnvelope reply;
            try {
                reply = _protection.OpenReply(ea.Body.ToArray(), call.Name, id);
            } catch (Exception ex) when (ex is CryptographicException or InvalidDataException) {
                // Unverified, corrupted, expired, or miscorrelated frame must not consume the waiter.
                return Task.CompletedTask;
            }

            if (reply.Deadline == call.Deadline) {
                call.Waiter.TrySetResult(reply);
            }

            return Task.CompletedTask;
        }

        public Task OnBasicReturnAsync(object sender, BasicReturnEventArgs ea) {
            if (ea.BasicProperties.CorrelationId is not { Length: > 0 } id
             || !Pending.TryGetValue(id, out var call)) {
                return Task.CompletedTask;
            }

            var error = new RequestDispatchException(
                DispatchOutcome.NotSent,
                "RabbitMQ returned the request as unroutable.");
            call.Waiter.TrySetException(error);
            return Task.CompletedTask;
        }

        public Task OnChannelShutdownAsync(object sender, ShutdownEventArgs args) {
            _onRetired(this, "RabbitMQ direct reply channel closed.");
            return Task.CompletedTask;
        }

        public Task OnConnectionShutdownAsync(object sender, ShutdownEventArgs args) {
            _onRetired(this, "RabbitMQ connection closed.");
            return Task.CompletedTask;
        }

        public Task OnUnregisteredAsync(object sender, ConsumerEventArgs args) {
            _onRetired(this, "RabbitMQ cancelled the direct reply consumer.");
            return Task.CompletedTask;
        }

        public void DetachCallbacks() {
            Consumer.ReceivedAsync             -= ReceiveAsync;
            Consumer.UnregisteredAsync         -= OnUnregisteredAsync;
            Channel.ChannelShutdownAsync       -= OnChannelShutdownAsync;
            Channel.BasicReturnAsync           -= OnBasicReturnAsync;
            Connection.ConnectionShutdownAsync -= OnConnectionShutdownAsync;
        }

        public void DisposeResources() {
            WriteLock.Dispose();
            Shutdown.Dispose();
        }
    }
}
