using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Controllers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Populates OAuth 2.0 discovery endpoint metadata from the installed Connect actions,
///     per
///     <seealso href="https://openid.net/specs/openid-connect-discovery-1_0.html#ProviderConfig">
///         OpenID Connect Discovery 1.0
///         §4: Obtaining OpenID Provider Configuration Information
///     </seealso>
///     .
/// </summary>
public sealed class AdviceDiscoveryBase(IServiceProviderIsService installed) : IDiscoveryAdvisor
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

        string? Endpoint(string action, string path) {
            return ConnectControllerConvention.HasAction(installed, action)
                ? CanonicalIssuer.Combine(issuer, path)
                : null;
        }

        var document = discovery.Document ??= new();
        document.AuthorizationEndpoint = Endpoint(nameof(ConnectController.AuthorizeGet), Endpoints.Authorize);
        document.TokenEndpoint = Endpoint(nameof(ConnectController.Token), Endpoints.Token);
        document.UserinfoEndpoint = Endpoint(nameof(ConnectController.Profile), Endpoints.Profile);
        document.DeviceAuthorizationEndpoint = Endpoint(nameof(ConnectController.Device), Endpoints.Device);
        document.IntrospectionEndpoint = Endpoint(nameof(ConnectController.Introspect), Endpoints.Introspect);
        document.RegistrationEndpoint = Endpoint(nameof(ConnectController.Register), Endpoints.Register);
        document.RevocationEndpoint = Endpoint(nameof(ConnectController.Revoke), Endpoints.Revoke);
        document.EndSessionEndpoint = Endpoint(nameof(ConnectController.EndSessionGet), Endpoints.EndSession);
        document.CheckSessionIframe = Endpoint(nameof(ConnectController.CheckSession), Endpoints.CheckSession);
        document.PushedAuthorizationRequestEndpoint = document.AuthorizationEndpoint is not null
            ? Endpoint(nameof(ConnectController.Par), Endpoints.Par)
            : null;
        document.JwksUri = CanonicalIssuer.Combine(issuer, Endpoints.Jwks);
        if (document.AuthorizationEndpoint is null) {
            document.ResponseTypesSupported = [];
            document.ResponseModesSupported = [];
            document.AuthorizationResponseIssParameterSupported = null;
            document.SubjectTypesSupported = null;
            document.IdTokenSigningAlgValuesSupported = null;
            document.ClaimsSupported = null;
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
