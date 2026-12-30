using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Jobs;

namespace Schemata.Push.StandardWebhooks.Features;

/// <summary>Configures the cadence and retry budget of managed WEV rechecks.</summary>
[DependsOn<StandardWebhooksFeature>]
public sealed class PeriodicVerificationFeature : FeatureBase
{
    internal const string PolicyKey = "StandardWebhookVerificationPolicy";

    public override int Order => StandardWebhookConstants.Orders.PeriodicVerification;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        var policy = schemata.Get<PushVerificationPolicy>(PolicyKey)
            ?? throw new InvalidOperationException("Standard Webhooks periodic verification policy was not configured.");
        policy.Validate();

        services.TryAddKeyedSingleton(StandardWebhookConstants.Provider, policy);
    }
}
