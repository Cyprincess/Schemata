using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceRequestScopeValidation{TApp}" />.</summary>
public static class AdviceRequestScopeValidation
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = AdviceRequestDeviceCodePolling.DefaultOrder + 10_000_000;
}

/// <summary>
///     Validates that all scopes in a token request exist and are permitted for the application,
///     per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc6749.html#section-4.1.3">
///         RFC 6749: The OAuth 2.0 Authorization
///         Framework §4.1.3: Access Token Request
///     </seealso>
///     .
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <seealso cref="AdviceAuthorizeGrantProfile{TApp}" />
public sealed class AdviceRequestScopeValidation<TApp>(IApplicationManager<TApp> apps) : ITokenRequestAdvisor<TApp>
    where TApp : SchemataApplication
{
    #region ITokenRequestAdvisor<TApp> Members

    public int Order => AdviceRequestScopeValidation.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext             ctx,
        TokenRequestContext<TApp> request,
        CancellationToken         ct = default
    ) {
        var application = request.Application;
        var payloadRequest = request.Request;
        if (application is null || payloadRequest is null || string.IsNullOrWhiteSpace(payloadRequest.Scope)) {
            return AdviseResult.Continue;
        }

        var requested = ScopeParser.Parse(payloadRequest.Scope);
        payloadRequest.Scopes = requested;
        if (requested.Count == 0) {
            return AdviseResult.Continue;
        }

        foreach (var s in requested) {
            await Permissions.RequireTrueAsync(await apps.HasScopeAsync(application, s, ct),
                OAuthErrors.InvalidScope, AuthorizationResources.INVALID_SCOPE);
        }

        return AdviseResult.Continue;
    }

    #endregion
}
