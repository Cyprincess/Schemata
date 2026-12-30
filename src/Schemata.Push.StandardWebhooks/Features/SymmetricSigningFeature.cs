using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Installs the <c>v1</c> HMAC-SHA256 signing scheme.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class SymmetricSigningFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.SymmetricSigning;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.Configure<StandardWebhookSigningOptions>(options => options.EnableV1 = true);
    }
}
