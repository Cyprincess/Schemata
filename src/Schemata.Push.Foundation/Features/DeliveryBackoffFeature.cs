using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation.Features;

/// <summary>Registers the default business retry policy for Push transports.</summary>
[DependsOn<SchemataPushFeature>]
public sealed class DeliveryBackoffFeature : FeatureBase
{
    internal const string BackoffKey = nameof(PushBackoff);

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        var backoff = schemata.Get<PushBackoff>(BackoffKey)
            ?? throw new InvalidOperationException("Push delivery backoff settings were not configured.");
        services.TryAddSingleton(backoff);
        services.TryAddScoped<IPushRetryPolicy, PushRetryPolicy>();
    }
}
