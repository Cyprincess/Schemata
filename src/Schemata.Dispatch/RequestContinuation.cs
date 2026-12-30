using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;

namespace Schemata.Dispatch;

/// <summary>Carries a revocable handler invocation between local execution scopes.</summary>
/// <param name="request">The original request being placed.</param>
/// <param name="atHandler">The optional wrapper for invoking the resolved handler.</param>
/// <param name="execution">The execution evidence to update at admission.</param>
public sealed class RequestContinuation<TRequest, TResponse>(
    TRequest request, RequestHandlerBoundary<TRequest, TResponse>? atHandler, ResourceDispatchExecution? execution = null)
    : IRequest<TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly Lock _entry = new();
    private bool _closed;

    /// <summary>Revokes entry if the destination has not entered the handler boundary.</summary>
    public void Abandon() {
        lock (_entry) _closed = true;
    }

    internal Task<TResponse> InvokeAsync(object key, AdviceContext context, CancellationToken ct) =>
        RequestTail.InvokeAsync<TRequest, TResponse>(request, key, context, ct, Enter);

    private Task<TResponse> Enter(IRequestHandler<TRequest, TResponse> handler, TRequest input, AdviceContext context, CancellationToken ct) {
        lock (_entry) {
            if (_closed) throw new OperationCanceledException("The request continuation is closed.", ct);
            _closed = true;
            // Abandonment returns only after the winning admission has published its evidence.
            execution?.MarkReached();
        }

        return atHandler is null ? handler.HandleAsync(input, context, ct) : atHandler(handler, input, context, ct);
    }
}

