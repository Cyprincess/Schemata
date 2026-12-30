#nullable enable

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Core;

namespace Schemata.Authorization.Foundation.Features;

/// <summary>
///     Registers JWT-Secured Authorization Request processing, per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9101.html">
///         RFC 9101: The OAuth 2.0 Authorization Framework: JWT-Secured Authorization Request (JAR)
///     </seealso>
///     .
/// </summary>
/// <remarks>
///     Installed by <c>UseJwtSecuredAuthorizationRequests()</c>; behavior is configured through
///     <see cref="JwtSecuredAuthorizationRequestsOptions" />. Add <c>none</c> to
///     <see cref="JwtSecuredAuthorizationRequestsOptions.SigningAlgorithms" /> to permit
///     unsecured OIDC Request Objects at the authorization endpoint. PAR always requires a signature.
/// </remarks>
public sealed class JwtSecuredAuthorizationRequestsFeature<TApp, TSecurity> : IAuthorizationFlowFeature
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
{
    public int Order => JwtSecuredAuthorizationRequestsFeature.DefaultOrder;

    public void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators) {
        services.AddOptions<JwtSecuredAuthorizationRequestsOptions>();
        services.TryAddScoped<RequestObjectDecrypter<TSecurity>>();
        services.TryAddScoped<RequestObjectReader<TApp, TSecurity>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryRequestObject<TSecurity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizeRequestAdvisor<TApp>, AdviceAuthorizeExternalRequestUri<TApp>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizeRequestAdvisor<TApp>, AdviceAuthorizeRequestObject<TApp, TSecurity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPushedAuthorizeAdvisor<TApp>, AdvicePushedAuthorizeRequestObject<TApp, TSecurity>>());

        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IRegistrationRequestAdvisor<TApp>,
            AdviceRegistrationJwtSecuredAuthorizationRequests<TApp, TSecurity>>());
    }
}

internal static class JwtSecuredAuthorizationRequestsFeature
{
    public const int DefaultOrder = TokenExchangeFeature.DefaultOrder + 100;
}
