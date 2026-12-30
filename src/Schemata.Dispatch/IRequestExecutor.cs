using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;

namespace Schemata.Dispatch;

/// <summary>Runs request pipelines in an existing execution scope.</summary>
public interface IRequestExecutor
{
    /// <summary>Starts a root pipeline with a fresh context in <paramref name="scope" />.</summary>
    Task<TResponse> StartAsync<TRequest, TResponse>(TRequest request, IServiceProvider scope, CancellationToken ct)
        where TRequest : IRequest<TResponse>;

    /// <summary>Starts a nested pipeline with its own context in the parent's scope.</summary>
    Task<TResponse> ExecuteAsync<TRequest, TResponse>(TRequest request, AdviceContext parent, CancellationToken ct)
        where TRequest : IRequest<TResponse>;

    /// <summary>Starts a nested pipeline with optional handler selection and invocation observation.</summary>
    Task<TResponse> ExecuteAsync<TRequest, TResponse>(
        TRequest request, AdviceContext parent, object? serviceKey,
        RequestHandlerBoundary<TRequest, TResponse>? atHandler, CancellationToken ct, ResourceDispatchExecution? execution = null)
        where TRequest : IRequest<TResponse>;
}
