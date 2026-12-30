using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Transport.RabbitMq;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary><see cref="EventProducerBuilder" /> extensions that enable RabbitMQ publishers.</summary>
public static class EventProducerBuilderRabbitMqExtensions
{
    /// <summary>Registers the unified <see cref="IEventBus" /> backed by <see cref="RabbitMqEventTransport" />.</summary>
    /// <param name="builder">The producer builder being configured.</param>
    /// <param name="configure">Topology settings for the target exchange.</param>
    /// <param name="connection">Broker connection settings shared with every other RabbitMQ client.</param>
    public static EventProducerBuilder UseRabbitMq(
        this EventProducerBuilder          builder,
        Action<RabbitMqEventOptions>?      configure  = null,
        Action<RabbitMqConnectionOptions>? connection = null
    ) {
        builder.Services.AddRabbitMqTransport(connection);

        var options = new RabbitMqEventOptions();
        configure?.Invoke(options);
        if (string.IsNullOrWhiteSpace(options.ExchangeName)) {
            throw new ArgumentException("RabbitMQ producer requires a non-empty ExchangeName.", nameof(configure));
        }

        if (string.IsNullOrWhiteSpace(options.ExchangeType)) {
            throw new ArgumentException("RabbitMQ producer requires a non-empty ExchangeType.", nameof(configure));
        }

        var snapshot = options.Clone();
        builder.Services.TryAddScoped<IEventBus, EventBus>();
        builder.Services.TryAddScoped<IEventTransport>(sp => new RabbitMqEventTransport(
            snapshot,
            sp.GetRequiredService<IRabbitMqConnectionProvider>()));

        return builder;
    }
}
