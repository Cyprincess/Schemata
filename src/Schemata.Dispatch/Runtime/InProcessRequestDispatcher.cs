using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Dispatch.Runtime;

/// <summary>Starts request pipelines in the dispatcher's current scope.</summary>
/// <param name="services">The execution scope for requests sent through this dispatcher.</param>
public sealed class InProcessRequestDispatcher(IServiceProvider services) : IRequestDispatcher
{
    /// <inheritdoc cref="IRequestDispatcher.SendAsync{TRequest,TResponse}" />
    public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : IRequest<TResponse>
        => services.GetRequiredService<IRequestExecutor>().StartAsync<TRequest, TResponse>(request, services, ct);
}
