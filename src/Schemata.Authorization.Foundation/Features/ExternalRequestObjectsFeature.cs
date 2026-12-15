using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Core;

namespace Schemata.Authorization.Foundation.Features;

/// <summary>
///     Registers bounded external <c>request_uri</c> retrieval and request-pipeline resolution
///     for registered client request objects.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
public sealed class ExternalRequestObjectsFeature<TApp> : IAuthorizationFlowFeature
    where TApp : SchemataApplication
{
    #region IAuthorizationFlowFeature Members

    public int Order => ExternalRequestObjectsFeature.DefaultOrder;

    public void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators) {
        services.AddOptions<ExternalRequestObjectOptions>()
                .Configure(configurators.PopOrDefault<ExternalRequestObjectOptions>())
                .Validate(options => options.Timeout > TimeSpan.Zero, "External request object timeout must be positive.")
                .Validate(options => options.MaximumResponseBytes is null or > 0, "External request object body limit must be positive.")
                .Validate(options => options.CacheLifetime > TimeSpan.Zero, "External request object cache lifetime must be positive.");

        services.TryAddScoped<IExternalRequestObjectResolver, ExternalRequestObjectResolver>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizeRequestAdvisor<TApp>, AdviceAuthorizeExternalRequestUri<TApp>>());
        services.AddHttpClient(ExternalRequestObjectResolver.HttpClientName)
                .ConfigureHttpClient((sp, client) => client.Timeout = sp.GetRequiredService<IOptions<ExternalRequestObjectOptions>>().Value.Timeout)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    }

    #endregion
}

internal static class ExternalRequestObjectsFeature
{
    public const int DefaultOrder = PushedAuthorizationRequestsFeature.DefaultOrder + 100;
}
