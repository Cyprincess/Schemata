using System;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Common;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary><see cref="EventConsumerBuilder" /> extensions that enable RabbitMQ consumers.</summary>
public static class EventConsumerBuilderRabbitMqExtensions
{
    /// <summary>Registers a named RabbitMQ consumer host over the shared transport.</summary>
    /// <param name="builder">The consumer builder being configured.</param>
    /// <param name="configure">Topology and allowlist settings for this consumer group.</param>
    /// <param name="connection">Broker connection settings shared with every other RabbitMQ client.</param>
    public static EventConsumerBuilder UseRabbitMq(
        this EventConsumerBuilder          builder,
        Action<RabbitMqEventOptions>?      configure  = null,
        Action<RabbitMqConnectionOptions>? connection = null
    ) {
        builder.Services.AddRabbitMqTransport(connection);

        var options = new RabbitMqEventOptions();
        configure?.Invoke(options);
        RabbitMqConsumerHost.ValidateConsumerOptions(options);

        var snapshot = options.Clone();
        var key      = new RabbitMqConsumerHostKey(snapshot.QueueName);

        builder.ConfigureScope(snapshot.QueueName, scope => {
            if (builder.Services.Any(d => d.IsKeyedService
                                       && d.ServiceType == typeof(RabbitMqConsumerHost)
                                       && Equals(d.ServiceKey, key))) {
                return;
            }

            builder.Services.AddKeyedSingleton(key, (sp, _) => new RabbitMqConsumerHost(
                sp,
                sp.GetRequiredService<IRabbitMqConnectionProvider>(),
                snapshot,
                sp.GetService<IOptions<JsonSerializerOptions>>() ?? Options.Create(SchemataJson.Default),
                scope,
                sp.GetService<ILogger<RabbitMqConsumerHost>>()));
            builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredKeyedService<RabbitMqConsumerHost>(key));
        });

        return builder;
    }

    private sealed record RabbitMqConsumerHostKey(string QueueName);
}
