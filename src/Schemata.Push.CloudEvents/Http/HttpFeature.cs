using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.CloudEvents.Features;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http;

/// <summary>Registers the plain CloudEvents HTTP binding under key <c>http</c>.</summary>
[DependsOn<CloudEventsFeature>]
public sealed class HttpFeature : FeatureBase
{
    public override int Order => CloudEventsConstants.Orders.Http;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddScoped<HttpCloudEventRequest>();
        services.TryAddKeyedScoped<ICloudEventBinding, CloudEventsHttpBinding>(CloudEventsConstants.Bindings.Http);
        services.TryAddKeyedScoped<IPushRegistrationValidator, HttpRegistrationValidator>(
            (CloudEventsConstants.Provider, CloudEventsConstants.Bindings.Http));
    }
}
