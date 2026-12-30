using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Dispatch.Runtime;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the RabbitMQ request dispatcher.</summary>
public static class SchemataDispatchRabbitMqServiceCollectionExtensions
{
    /// <summary>
    ///     Selects RabbitMQ for public request dispatch and installs the consumer host.
    ///     Register the shared transport with <c>AddRabbitMqTransport</c> if the host does not already install it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Broker topology, timeouts, service identity, and concurrency limits.</param>
    public static IServiceCollection AddRabbitMqRequestDispatcher(
        this IServiceCollection        services,
        Action<RabbitMqRequestOptions> configure
    ) {
        services.AddDispatch();
        services.Configure(configure);
        services.TryAddScoped(typeof(IRequestCodec<,>), typeof(DefaultRequestCodec<,>));
        services.TryAddSingleton<RequestProtection>();
        services.TryAddSingleton<DirectReplySession>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestDispatcherScopeFactory, RabbitMqRequestDispatcherScopeFactory>());
        services.AddHostedService<RabbitMqRequestConsumerHost>();

        return services;
    }
}
