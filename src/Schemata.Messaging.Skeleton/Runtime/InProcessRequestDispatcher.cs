using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Abstractions.Advisors;

namespace Schemata.Messaging.Skeleton.Runtime;

/// <summary>
///     Dispatches commands and queries inside the current process: constructs one
///     <see cref="AdviceContext" /> per dispatch and passes it to the registered
///     <see cref="IRequestPipelineAdvisor{TRequest,TResponse}" /> chain and the request's single
///     handler for a <see cref="ICommand" />, <see cref="ICommand{TResult}" /> or
///     <see cref="IQuery{TResult}" />. A plain <see cref="IRequest{TResponse}" />
///     runs only its explicitly registered validation stage.
/// </summary>
/// <remarks>
///     Public and unifying: a single implementation answers <see cref="ICommandDispatcher" />,
///     <see cref="IQueryDispatcher" /> and the plain <see cref="IRequestDispatcher" />. The handler
///     is resolved lazily at the tail of the chain, so an advisor that short-circuits without calling
///     its continuation never triggers the missing-handler guard.
/// </remarks>
/// <param name="services">
///     The root <see cref="IServiceProvider" /> used both to resolve the request's handler and to
///     seed each dispatch's <see cref="AdviceContext" />.
/// </param>
public sealed class InProcessRequestDispatcher(IServiceProvider services) : ICommandDispatcher, IQueryDispatcher
{
    /// <inheritdoc cref="IRequestDispatcher.SendAsync{TRequest,TResponse}" />
    public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : IRequest<TResponse>
        => ExecuteAsync<TRequest, TResponse>(request, null, false, ct);

    /// <summary>
    ///     Selects a keyed handler at the continuation tail while preserving the request's validation
    ///     and command/query advisor chain.
    /// </summary>
    public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, object serviceKey, CancellationToken ct = default)
        where TRequest : IRequest<TResponse>
        => ExecuteAsync<TRequest, TResponse>(request, serviceKey, true, ct);

    /// <summary>
    ///     Dispatches locally and allows the caller to observe the selected handler invocation after
    ///     validation and pipeline advisors permit it.
    /// </summary>
    /// <typeparam name="TRequest">The request message type.</typeparam>
    /// <typeparam name="TResponse">The handler response type.</typeparam>
    /// <param name="request">The request message.</param>
    /// <param name="serviceKey">The handler key, or <see langword="null" /> for an unkeyed handler.</param>
    /// <param name="atHandler">An optional boundary around the selected handler invocation.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The dispatch response.</returns>
    public Task<TResponse> SendAsync<TRequest, TResponse>(
        TRequest request,
        object? serviceKey,
        Func<IRequestHandler<TRequest, TResponse>, TRequest, AdviceContext, CancellationToken, Task<TResponse>>? atHandler,
        CancellationToken ct
    ) where TRequest : IRequest<TResponse>
        => ExecuteAsync(request, serviceKey, serviceKey is not null, ct, atHandler);

    private async Task<TResponse> ExecuteAsync<TRequest, TResponse>(
        TRequest request, object? serviceKey, bool keyed, CancellationToken ct,
        Func<IRequestHandler<TRequest, TResponse>, TRequest, AdviceContext, CancellationToken, Task<TResponse>>? atHandler = null)
        where TRequest : IRequest<TResponse> {
        var ctx        = new AdviceContext(services);
        var validation = services.GetKeyedService<IRequestPipelineAdvisor<TRequest, TResponse>>(RequestPipelineStages.Validation);

        if (request is not (ICommand or ICommand<TResponse> or IQuery<TResponse>)) {
            return await (validation is null ? Handle(ct) : validation.AdviseAsync(ctx, request, Handle, ct));
        }

        var advisors = services.GetServices<IRequestPipelineAdvisor<TRequest, TResponse>>()
                               .OrderBy(advisor => advisor.Order)
                               .ToList();
        if (validation is not null) {
            var index = advisors.FindIndex(advisor => advisor.Order > validation.Order);
            if (index < 0) advisors.Add(validation);
            else advisors.Insert(index, validation);
        }

        RequestHandlerContinuation<TResponse> next = Handle;
        for (var i = advisors.Count - 1; i >= 0; i--) {
            var advisor    = advisors[i];
            var downstream = next;
            next = token => advisor.AdviseAsync(ctx, request, downstream, token);
        }

        return await next(ct);

        Task<TResponse> Handle(CancellationToken token) {
            var handler = ResolveHandler();
            return atHandler is null ? handler.HandleAsync(request, ctx, token) : atHandler(handler, request, ctx, token);
        }

        IRequestHandler<TRequest, TResponse> ResolveHandler() {
            if (keyed) {
                return services.GetRequiredKeyedService<IRequestHandler<TRequest, TResponse>>(serviceKey);
            }

            var handlers = services.GetServices<IRequestHandler<TRequest, TResponse>>().ToList();

            return handlers.Count switch {
                1 => handlers[0],
                0 => throw new InvalidOperationException(
                    $"No request handler registered for request type '{typeof(TRequest).FullName}'."),
                _ => throw new InvalidOperationException(
                    $"Multiple request handlers registered for request type '{typeof(TRequest).FullName}'. Expected exactly one."),
            };
        }
    }

    /// <inheritdoc cref="ICommandDispatcher.SendAsync{TCommand}" />
    public Task SendAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : ICommand
        => SendAsync<TCommand, Unit>(command, ct);
}
