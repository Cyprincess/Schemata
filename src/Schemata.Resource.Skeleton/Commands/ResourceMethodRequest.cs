using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;

namespace Schemata.Resource.Skeleton.Commands;

/// <summary>
///     Carries the registered verb and addressed target through the resource pipeline. The inner
///     <typeparamref name="TRequest" /> remains the method's own command and keeps its handler pipeline.
/// </summary>
/// <typeparam name="TEntity">The resource entity type the method belongs to.</typeparam>
/// <typeparam name="TRequest">The method's request DTO type.</typeparam>
/// <typeparam name="TResponse">The method's response type.</typeparam>
/// <param name="Verb">The verb in lowerCamelCase as declared by the method's transport surface.</param>
/// <param name="Name">Instance canonical name; <see langword="null" /> for collection-scoped methods.</param>
/// <param name="Request">The method's request payload.</param>
/// <param name="Principal">The authenticated caller, or <see langword="null" /> for anonymous calls.</param>
/// <param name="Parent">The canonical parent of a nested collection target; <see langword="null" /> for root collections and instance targets.</param>
public sealed record ResourceMethodRequest<TEntity, TRequest, TResponse>(
    string           Verb,
    string?          Name,
    TRequest         Request,
    ClaimsPrincipal? Principal,
    string?          Parent = null
) : ICommand<TResponse>, IRequestPrincipal, IResourceDispatchEnvelope
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<TResponse>
    where TResponse : class
{
    public ClaimsPrincipal? Principal { get; set; } = Principal;

    /// <inheritdoc />
    [JsonIgnore]
    public ResourceDispatchExecution? Dispatch { get; set; }

    /// <summary>
    ///     Runs the original business pipeline on the envelope's execution side. A failure after the
    ///     handler starts leaves unknown completion unless the handler already returned successfully.
    /// </summary>
    /// <param name="dispatcher">The execution-side dispatcher.</param>
    /// <param name="key">The handler registration key, or <see langword="null" /> for an unkeyed handler.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The business pipeline's response.</returns>
    public Task<TResponse> DispatchInnerAsync(InProcessRequestDispatcher dispatcher, object? key, CancellationToken ct) {
        return dispatcher.SendAsync<TRequest, TResponse>(Request, key, Dispatch is { } execution ? Observe(execution) : null, ct);

        static Func<IRequestHandler<TRequest, TResponse>, TRequest, AdviceContext, CancellationToken, Task<TResponse>>
            Observe(ResourceDispatchExecution execution) => async (handler, request, ctx, token) => {
                execution.MarkReached();
                var result = await handler.HandleAsync(request, ctx, token);
                object? committed = result;
                if (committed is not null) {
                    execution.MarkCommitted();
                }
                return result;
            };
    }
}

