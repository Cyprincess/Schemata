using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Foundation.Extensions;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Messaging.Skeleton;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Core;

using Schemata.Authorization.Foundation.Controllers;

namespace Schemata.Authorization.Foundation.Features;

/// <summary>
///     Registers the dynamic client registration create and read capabilities, per
/// <seealso href="https://openid.net/specs/openid-connect-registration-1_0.html">
///     OpenID Connect Dynamic Client Registration 1.0
/// </seealso>
/// :
/// the registration endpoint handler and discovery metadata.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TSecurity">The security entity type.</typeparam>
/// <typeparam name="TToken">The token entity type.</typeparam>
/// <remarks>
///     Installed via <c>UseDynamicClientRegistration()</c> on
///     <c>SchemataAuthorizationBuilder</c>; the replace and
///     delete management capabilities are installed separately by
///     <c>UseRegistrationReplace()</c> and <c>UseRegistrationDelete()</c>. Registration
///     requests pass an initial access token gate: the host supplies an
///     <c>IInitialAccessTokenValidator</c>; without one every request is denied with 401.
/// </remarks>
public sealed class DynamicRegistrationFeature<TApp, TSecurity, TToken> : IAuthorizationFlowFeature
    where TApp : SchemataApplication, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    #region IAuthorizationFlowFeature Members

    public int Order => DynamicRegistrationFeature.DefaultOrder;

    public void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators) {
        services.EnableCapability(schemata, AuthorizationCapabilities.Register);
        services.TryAddScoped<RegisterEndpoint, RegisterHandler<TApp, TSecurity, TToken>>();
        services.TryAddScoped<
            IRequestHandler<RegisterEndpointQuery, RegistrationResponse>,
            EndpointDispatchHandler<RegisterEndpointQuery, RegisterEndpoint, RegistrationResponse>>();
        services.TryAddScoped<
            IRequestHandler<RegisterReadQuery, RegistrationResponse?>,
            EndpointDispatchHandler<RegisterReadQuery, RegisterEndpoint, RegistrationResponse?>>();
        services.AddHttpClient(nameof(RegistrationMetadataMapper))
                .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryRegistration>());
    }

    #endregion
}


/// <summary>
///     Ordering anchor for <see cref="DynamicRegistrationFeature" /> so successor features can chain
///     off its <c>DefaultOrder</c> without naming type arguments.
/// </summary>
internal static class DynamicRegistrationFeature
{
    /// <summary>The default feature ordering value (chained after its predecessor).</summary>
    public const int DefaultOrder = DemonstratingProofOfPossessionFeature.DefaultOrder + 100;
}
