using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;

namespace Schemata.Dispatch;

/// <summary>Selects where the handler stage runs after the request pipeline reaches it.</summary>
public interface IRequestRoute<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>
    ///     Invokes the handler stage in the selected location, passing any invocation boundary and
    ///     entry evidence to that location. A null <paramref name="parent" /> marks a root request.
    /// </summary>
    Task<TResponse> InvokeAsync(
        TRequest request, AdviceContext context, AdviceContext? parent, CancellationToken ct,
        RequestHandlerBoundary<TRequest, TResponse>? atHandler = null, ResourceDispatchExecution? execution = null);
}
