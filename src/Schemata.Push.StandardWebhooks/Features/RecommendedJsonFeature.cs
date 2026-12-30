using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Registers delivery-time projection to the recommended Standard Webhooks JSON envelope.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class RecommendedJsonFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.RecommendedJson;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddSingleton<StandardWebhookJson>();
    }
}
