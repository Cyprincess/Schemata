using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Enables active overlap-key rotation for Standard Webhooks signing.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class RotationFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.Rotation;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.Configure<StandardWebhookSigningOptions>(options => options.EnableRotation = true);
    }
}
