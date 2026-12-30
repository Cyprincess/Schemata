using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Base Standard Webhooks feature registering request signing services in the host container.</summary>
[DependsOn<SchemataPushFeature>]
public sealed class StandardWebhooksFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.Base;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddOptions<StandardWebhookSigningOptions>();
        services.TryAddScoped<StandardWebhookSigning>();
        services.TryAddScoped<StandardWebhookRequest>();
        services.TryAddKeyedScoped<IPushRegistrationValidator, StandardWebhookRegistrationValidator>(StandardWebhookConstants.Provider);
    }
}
