using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>
///     Scoped request dispatcher facade validating contracts, capturing ambient
///     <see cref="MessageContext" /> and verified <see cref="RequestIdentity" /> in the caller's
///     DI scope, exchanging protected Direct Reply-To envelopes through
///     <see cref="DirectReplySession" />, and decoding responses back in the original scope.
/// </summary>
internal sealed class RabbitMqRequestDispatcher : IRequestDispatcher
{
    private readonly IServiceProvider                 _services;
    private readonly RequestContracts                 _contracts;
    private readonly IOptions<RabbitMqRequestOptions> _options;
    private readonly TimeProvider                     _clock;

    public RabbitMqRequestDispatcher(
        IServiceProvider                 services,
        RequestContracts                 contracts,
        IOptions<RabbitMqRequestOptions> options,
        TimeProvider?                    clock = null
    ) {
        _services  = services  ?? throw new ArgumentNullException(nameof(services));
        _contracts = contracts ?? throw new ArgumentNullException(nameof(contracts));
        _options   = options   ?? throw new ArgumentNullException(nameof(options));
        _clock     = clock     ?? TimeProvider.System;
    }

    public async Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : IRequest<TResponse> {
        ArgumentNullException.ThrowIfNull(request);

        if (ResponseShape<TResponse>.IsStream) {
            throw new NotSupportedException("RabbitMQ request streaming is not supported.");
        }

        var contract = _contracts.Require(typeof(TRequest), typeof(TResponse));

        var timeoutMs = _options.Value.RequestTimeoutMs;
        if (timeoutMs <= 0) {
            throw new InvalidOperationException("RabbitMqRequestOptions.RequestTimeoutMs must be positive.");
        }

        // Compute the absolute deadline BEFORE context capture and request encoding.
        var deadline = _clock.GetUtcNow() + TimeSpan.FromMilliseconds(timeoutMs);

        var context = await MessageContexts.CaptureAsync(_services, ct);
        var caller  = request is IRequestPrincipal carrier ? RequestIdentity.Capture(carrier.Principal) : null;
        var body    = contract.EncodeRequest(request, _services);

        var session = _services.GetRequiredService<DirectReplySession>();
        var reply = await session.ExchangeAsync(contract, body, caller, context, deadline, ct);

        if (reply.Error is { } failure) {
            throw DefaultRequestFailureCodec.Reconstruct(failure, _services);
        }

        if (reply.Body is not { } value) {
            throw new RequestDispatchException(DispatchOutcome.Unknown, "Trusted dispatch reply had no outcome.");
        }

        object? decoded;
        try {
            decoded = contract.DecodeResponse(value.Value, _services);
        } catch (Exception ex) {
            throw new RequestDispatchException(DispatchOutcome.Unknown, "Failed to decode trusted dispatch reply.", ex);
        }

        if (decoded is null) {
            if (default(TResponse) is not null) {
                throw new RequestDispatchException(DispatchOutcome.Unknown, "Trusted dispatch reply decoded to null for a non-nullable response type.");
            }

            // Runtime-checked: default(TResponse) is null (reference type or Nullable<T>).
            return default!;
        }

        return (TResponse)decoded;
    }

    private static class ResponseShape<TResponse>
    {
        internal static readonly bool IsStream = IsSequence(typeof(TResponse)) || typeof(TResponse).GetInterfaces().Any(IsSequence);
        private static bool IsSequence(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>);
    }
}
