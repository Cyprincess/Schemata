using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Populates the base OAuth 2.0 discovery metadata: <c>token_endpoint</c> and <c>jwks_uri</c>,
///     per
///     <seealso href="https://openid.net/specs/openid-connect-discovery-1_0.html#ProviderConfig">
///         OpenID Connect Discovery 1.0
///         §4: Obtaining OpenID Provider Configuration Information
///     </seealso>
///     .
/// </summary>
/// <seealso cref="AdviceDiscoveryUserInfo" />
public sealed class AdviceDiscoveryBase : IDiscoveryAdvisor
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Base;

    #region IDiscoveryAdvisor Members

    public int Order => DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        DiscoveryContext  discovery,
        CancellationToken ct = default
    ) {
        var issuer = discovery.Issuer;

        var capabilities = ctx.ServiceProvider.GetService<AuthorizationCapabilityRegistry>();

        discovery.Document             ??= new();
        discovery.Document.TokenEndpoint = capabilities is not null && capabilities.Has(AuthorizationCapabilities.Token)
                                               ? CanonicalIssuer.Combine(issuer, Endpoints.Token)
                                               : null;
        discovery.Document.JwksUri       =   CanonicalIssuer.Combine(issuer, Endpoints.Jwks);
        if (capabilities is null || !capabilities.Has(AuthorizationCapabilities.Authorize)) {
            discovery.Document.ResponseTypesSupported = null;
            discovery.Document.ResponseModesSupported = null;
            discovery.Document.AuthorizationResponseIssParameterSupported = null;
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
