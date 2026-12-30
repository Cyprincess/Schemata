using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Jobs;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Enables WEV and requires a verified managed subscription for business sends.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class EndpointVerificationFeature : FeatureBase
{
    public override int Order => StandardWebhookConstants.Orders.EndpointVerification;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddScoped<StandardWebhookVerification>();
        services.TryAddKeyedScoped(StandardWebhookConstants.Provider, (sp, _) => {
            var verification = sp.GetRequiredService<StandardWebhookVerification>();
            return new PushBindingVerifier(verification.ProbeAsync, verification.OnPausedAsync);
        });
    }
}
