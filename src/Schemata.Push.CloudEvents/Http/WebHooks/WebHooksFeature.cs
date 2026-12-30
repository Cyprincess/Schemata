using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http.WebHooks;

/// <summary>Registers the CloudEvents HTTP Web Hooks binding under key <c>http-webhooks</c> without installing any public HTTP route.</summary>
[DependsOn<HttpFeature>]
public sealed class WebHooksFeature : FeatureBase
{
    public override int Order => CloudEventsConstants.Orders.HttpWebHooks;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddOptions<WebHookConsentOptions>().Validate(options => options.CallbackDefaultRate > 0
            && options.ChallengeLifetime > System.TimeSpan.Zero && options.ChallengeLifetime <= System.TimeSpan.FromHours(1)
            && (options.CallbackBaseUri is not { } callback || CloudEventsHttpDestination.IsValidAddress(callback)
                && callback.AbsolutePath.EndsWith('/') && callback.Query.Length == 0));
        services.TryAddScoped<WebHookConsent>();
        services.TryAddScoped<WebHookResponse>();
        services.TryAddKeyedScoped<ICloudEventBinding, CloudEventsWebHookBinding>(CloudEventsConstants.Bindings.HttpWebHooks);
        services.TryAddKeyedScoped<IPushRegistrationValidator>(
            (CloudEventsConstants.Provider, CloudEventsConstants.Bindings.HttpWebHooks),
            static (_, _) => new HttpRegistrationValidator(webHooks: true));
    }
}
