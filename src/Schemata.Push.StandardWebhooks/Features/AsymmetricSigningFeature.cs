using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Installs the <c>v2a</c> pure Ed25519 signing scheme.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class AsymmetricSigningFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.AsymmetricSigning;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.Configure<StandardWebhookSigningOptions>(options => options.EnableV2a = true);
    }
}
