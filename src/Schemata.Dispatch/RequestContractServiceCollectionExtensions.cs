using System;
using System.Reflection;
using Schemata.Dispatch;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers stable names and closed request types independently of transport options.</summary>
public static class RequestContractServiceCollectionExtensions
{
    private static readonly MethodInfo Register = ((Func<IServiceCollection, string, IServiceCollection>)
        AddRequestContract<IRequest<object>, object>).Method.GetGenericMethodDefinition();

    /// <summary>Adds closed request metadata for a sender or receiver to use.</summary>
    public static IServiceCollection AddRequestContract<TRequest, TResponse>(this IServiceCollection services, string name)
        where TRequest : IRequest<TResponse> => services.AddSingleton<RequestContract>(new RequestContract<TRequest, TResponse>(name));

    /// <summary>Adds the same registration when the closed types are known only at runtime.</summary>
    public static IServiceCollection AddRequestContract(this IServiceCollection services, Type request, Type response, string name) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        if (request.ContainsGenericParameters || response.ContainsGenericParameters
            || !typeof(IRequest<>).MakeGenericType(response).IsAssignableFrom(request)) {
            throw new ArgumentException($"'{request}' must implement a closed IRequest<{response}>.", nameof(request));
        }

        var register = Register.MakeGenericMethod(request, response)
             .CreateDelegate<Func<IServiceCollection, string, IServiceCollection>>();
        return register(services, name);
    }
}
