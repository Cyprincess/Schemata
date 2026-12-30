using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.CloudEvents.Features;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Nats;

/// <summary>Registers the CloudEvents NATS Core JSON binding under key <c>nats</c>.</summary>
[DependsOn<CloudEventsFeature>]
public sealed class NatsFeature : FeatureBase
{
    public override int Order => CloudEventsConstants.Orders.Nats;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddScoped<NatsPublisher>();
        services.TryAddKeyedScoped<ICloudEventBinding, NatsCloudEventBinding>(CloudEventsConstants.Bindings.Nats);
        services.TryAddKeyedScoped<IPushRegistrationValidator, NatsRegistrationValidator>(
            (CloudEventsConstants.Provider, CloudEventsConstants.Bindings.Nats));
    }
}
