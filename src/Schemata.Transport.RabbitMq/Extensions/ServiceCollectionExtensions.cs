using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Transport.RabbitMq;
using Schemata.Transport.RabbitMq.Runtime;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary><see cref="IServiceCollection" /> extensions that install the shared RabbitMQ transport.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the shared broker connection provider. Safe to call from every RabbitMQ-backed
    ///     component: repeated calls resolve to the same singleton, which is what keeps one connection
    ///     per process.
    /// </summary>
    public static IServiceCollection AddRabbitMqTransport(
        this IServiceCollection            services,
        Action<RabbitMqConnectionOptions>? configure = null
    ) {
        services.TryAddSingleton<IRabbitMqConnectionProvider, RabbitMqConnectionProvider>();

        if (configure is not null) {
            services.Configure(configure);
        }

        return services;
    }
}
