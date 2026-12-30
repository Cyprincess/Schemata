using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.Advisors;

namespace Schemata.Dispatch.Runtime;

internal sealed class RequestExecutor : IRequestExecutor
{
    public Task<TResponse> StartAsync<TRequest, TResponse>(TRequest request, IServiceProvider scope, CancellationToken ct)
        where TRequest : IRequest<TResponse>
        => RunAsync<TRequest, TResponse>(request, scope, null, ct);

    public Task<TResponse> ExecuteAsync<TRequest, TResponse>(TRequest request, AdviceContext parent, CancellationToken ct)
        where TRequest : IRequest<TResponse>
        => RunAsync<TRequest, TResponse>(request, parent.ServiceProvider, parent, ct);

    public Task<TResponse> ExecuteAsync<TRequest, TResponse>(
        TRequest request, AdviceContext parent, object? serviceKey,
        RequestHandlerBoundary<TRequest, TResponse>? atHandler, CancellationToken ct, ResourceDispatchExecution? execution = null)
        where TRequest : IRequest<TResponse>
        => RunAsync(request, parent.ServiceProvider, parent, ct, serviceKey, atHandler, execution);

    internal static async Task<TResponse> RunAsync<TRequest, TResponse>(
        TRequest request, IServiceProvider scope, AdviceContext? parent, CancellationToken ct,
        object? serviceKey = null, RequestHandlerBoundary<TRequest, TResponse>? atHandler = null,
        ResourceDispatchExecution? execution = null)
        where TRequest : IRequest<TResponse> {
        var context = new AdviceContext(scope);
        var validation = scope.GetKeyedService<IRequestPipelineAdvisor<TRequest, TResponse>>(RequestPipelineStages.Validation);

        if (request is not (ICommand or ICommand<TResponse> or IQuery<TResponse>)) {
            return await (validation is null ? Handle(ct) : validation.AdviseAsync(context, request, Handle, ct));
        }

        var advisors = scope.GetServices<IRequestPipelineAdvisor<TRequest, TResponse>>()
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
            next = token => advisor.AdviseAsync(context, request, downstream, token);
        }

        return await next(ct);

        Task<TResponse> Handle(CancellationToken token) {
            if (serviceKey is null && scope.GetService<IRequestRoute<TRequest, TResponse>>() is { } route) {
                return route.InvokeAsync(request, context, parent, token, atHandler, execution);
            }

            return RequestTail.InvokeAsync(request, serviceKey, context, token, atHandler, execution);
        }
    }
}
