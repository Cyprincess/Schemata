using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Features;

/// <summary>Registers the default business projection and shared JSON encoder.</summary>
[DependsOn<SchemataPushFeature>]
public sealed class CloudEventsFeature : FeatureBase
{
    public override int Order => CloudEventsConstants.Orders.Base;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddScoped<CloudEventProjection>();
        services.TryAddScoped<JsonCloudEventFormat>();
        services.TryAddKeyedScoped<IPushRegistrationValidator, CloudEventsRegistrationValidator>(CloudEventsConstants.Provider);
    }
}
