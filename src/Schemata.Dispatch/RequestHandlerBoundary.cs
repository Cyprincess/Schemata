using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;

namespace Schemata.Dispatch;

/// <summary>Wraps invocation of a resolved handler after admission in its execution context.</summary>
public delegate Task<TResponse> RequestHandlerBoundary<TRequest, TResponse>(
    IRequestHandler<TRequest, TResponse> handler, TRequest request, AdviceContext context, CancellationToken ct)
    where TRequest : IRequest<TResponse>;
