using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;

namespace Schemata.Dispatch;

/// <summary>Resolves and invokes the handler without restarting the request pipeline.</summary>
public static class RequestTail
{
    private delegate Task<object?> Invoker(IMessage payload, object key, AdviceContext context, CancellationToken ct);

    private static readonly MethodInfo InvokeMethod =
        ((Invoker)InvokeBoxedAsync<IRequest<object>, object>).Method.GetGenericMethodDefinition();

    private static readonly MethodInfo ContinueMethod =
        ((Invoker)InvokeContinuationAsync<IRequest<object>, object>).Method.GetGenericMethodDefinition();

    private static readonly ConcurrentDictionary<Type, Type> ResponseTypes = new();
    private static readonly ConcurrentDictionary<(Type Request, Type Response), Invoker> Invokers = new();

    /// <summary>
    ///     Invokes the keyed handler or the single unkeyed handler in <paramref name="context" />.
    ///     Uses a registered handler boundary when the caller does not supply one.
    /// </summary>
    public static Task<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, object? key, AdviceContext context, CancellationToken ct,
        RequestHandlerBoundary<TRequest, TResponse>? atHandler = null, ResourceDispatchExecution? execution = null)
        where TRequest : IRequest<TResponse> {
        var scope = context.ServiceProvider;
        var handler = key is null
            ? ResolveHandler<TRequest, TResponse>(scope)
            : scope.GetRequiredKeyedService<IRequestHandler<TRequest, TResponse>>(key);
        atHandler ??= scope.GetService<RequestHandlerBoundary<TRequest, TResponse>>();
        execution?.MarkReached();
        return atHandler is null ? handler.HandleAsync(request, context, ct) : atHandler(handler, request, context, ct);
    }

    /// <summary>Invokes a keyed handler using the declared Ask or Tell contract.</summary>
    public static Task<object?> InvokeAsync(Type requestType, Type? responseType, IMessage payload, object key,
        AdviceContext context, CancellationToken ct) {
        if (!requestType.IsInstanceOfType(payload)) {
            throw new InvalidOperationException($"The payload is not assignable to '{requestType}'.");
        }

        responseType ??= ResponseTypes.GetOrAdd(requestType, ResolveResponseType);
        var invoke = Invokers.GetOrAdd((requestType, responseType), static pair => {
            if (!typeof(IRequest<>).MakeGenericType(pair.Response).IsAssignableFrom(pair.Request)) {
                throw new InvalidOperationException($"'{pair.Request}' does not declare an IRequest<{pair.Response}> contract.");
            }

            var method = pair.Request.IsGenericType && pair.Request.GetGenericTypeDefinition() == typeof(RequestContinuation<,>)
                ? ContinueMethod.MakeGenericMethod(pair.Request.GetGenericArguments())
                : InvokeMethod.MakeGenericMethod(pair.Request, pair.Response);
            return method.CreateDelegate<Invoker>();
        });
        return invoke(payload, key, context, ct);
    }

    private static async Task<object?> InvokeBoxedAsync<TRequest, TResponse>(IMessage payload, object key, AdviceContext context, CancellationToken ct)
        where TRequest : IRequest<TResponse> =>
        await InvokeAsync<TRequest, TResponse>((TRequest)payload, key, context, ct);

    private static async Task<object?> InvokeContinuationAsync<TRequest, TResponse>(IMessage payload, object key, AdviceContext context, CancellationToken ct)
        where TRequest : IRequest<TResponse> =>
        await ((RequestContinuation<TRequest, TResponse>)payload).InvokeAsync(key, context, ct);

    private static Type ResolveResponseType(Type requestType) {
        if (requestType.IsGenericType && requestType.GetGenericTypeDefinition() == typeof(IRequest<>)) {
            return requestType.GetGenericArguments()[0];
        }

        Type? responseType = null;
        foreach (var contract in requestType.GetInterfaces()) {
            if (!contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof(IRequest<>)) continue;
            if (responseType is not null) {
                throw new InvalidOperationException($"'{requestType}' declares multiple response types. Specify the request's response contract.");
            }

            responseType = contract.GetGenericArguments()[0];
        }

        return responseType ?? throw new InvalidOperationException($"'{requestType}' does not implement {typeof(IRequest<>)}.");
    }

    private static IRequestHandler<TRequest, TResponse> ResolveHandler<TRequest, TResponse>(IServiceProvider scope)
        where TRequest : IRequest<TResponse> {
        using var handlers = scope.GetServices<IRequestHandler<TRequest, TResponse>>().GetEnumerator();
        if (!handlers.MoveNext()) {
            throw new InvalidOperationException(
                $"No request handler registered for request type '{typeof(TRequest).FullName}'.");
        }

        var handler = handlers.Current;
        if (handlers.MoveNext()) {
            throw new InvalidOperationException(
                $"Multiple request handlers registered for request type '{typeof(TRequest).FullName}'. Expected exactly one.");
        }

        return handler;
    }
}
