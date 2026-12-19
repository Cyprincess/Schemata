using System.Collections.Generic;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceAuthorizeClientAndRedirect{TApp}" />.</summary>
public static class AdviceAuthorizeClientAndRedirect
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>
///     Validates the client_id, resolves the application, validates the redirect_uri, and validates the response_type
///     and response_mode,
///     per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc6749.html#section-4.1.2.1">
///         RFC 6749: The OAuth 2.0 Authorization
///         Framework §4.1.2.1: Error Response
///     </seealso>
///     ,
///     <seealso href="https://openid.net/specs/openid-connect-core-1_0.html#AuthRequest">
///         OpenID Connect Core 1.0
///         §3.1.2.1: Authentication Request
///     </seealso>
///     ,
///     and
///     <seealso href="https://openid.net/specs/oauth-v2-multiple-response-types-1_0.html">
///         OAuth 2.0 Multiple Response Type
///         Encoding Practices 1.0
///     </seealso>
///     .
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <remarks>
///     Response type combinations are canonicalized to ordinal component order so that
///     <c>"id_token token"</c> and <c>"token id_token"</c> are treated identically.
/// </remarks>
/// <seealso cref="AdviceAuthorizeEndpointPermission{TApp}" />
public sealed class AdviceAuthorizeClientAndRedirect<TApp>(
    IApplicationManager<TApp>              apps,
    IOptions<SchemataAuthorizationOptions> options,
    IOptions<CodeFlowOptions>?             code = null
) : IAuthorizeAdvisor<TApp>, IPushedAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication

{
    #region IAuthorizeAdvisor<TApp> Members

    public int Order => AdviceAuthorizeClientAndRedirect.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        if (authz.Request is not { } request || string.IsNullOrWhiteSpace(request.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidClient, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ClientId });
        }

        var application = await apps.FindByClientIdAsync(request.ClientId, ct);
        if (application is null) {
            throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        authz.Application = application;

        var redirectUri = request.RedirectUri;
        if (string.IsNullOrWhiteSpace(redirectUri) || !await apps.ValidateRedirectUriAsync(application, redirectUri, ct)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REDIRECT_URI);
        }

        request.ResponseType = string.IsNullOrWhiteSpace(request.ResponseType)
            ? string.Empty
            : SchemataApplicationMetadata.CanonicalizeResponseType(request.ResponseType);

        var responseTypeComponents = request.ResponseType.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var responseTypes = request.ResponseTypes = new(responseTypeComponents, StringComparer.Ordinal);
        var allowed = options.Value.AllowedResponseModes;
        var mode = ResponseModeService.ResolveAllowedMode(request.ResponseMode, request.ResponseType, allowed);
        var unsafeQuery = mode == ResponseModes.Query && code?.Value.RequireResponseModeSafety != false
                       && (responseTypes.Contains(ResponseTypes.Token) || responseTypes.Contains(ResponseTypes.IdToken));

        // Token-in-query failures use the fragment error channel only when the server allows it.
        authz.ResponseMode = unsafeQuery
            ? ResponseModeService.ResolveAllowedMode(ResponseModes.Fragment, null, allowed)
            : mode;
        if (authz.ResponseMode is not null) {
            authz.RedirectUri = redirectUri;
            authz.State = request.State;
        }

        if (authz.ResponseMode is null || unsafeQuery) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED,
                new Dictionary<string, string?> { ["value"] = Parameters.ResponseMode }) {
                OmitErrorParameters = authz.ResponseMode is null,
            };
        }

        if (responseTypeComponents.Length > 1 && responseTypes.Contains(ResponseTypes.None)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.ResponseType });
        }

        if (!SchemataApplicationMetadata.IsSupportedResponseType(options.Value.AllowedResponseTypes, request.ResponseType)) {
            throw new OAuthException(OAuthErrors.UnsupportedResponseType, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.ResponseType });
        }

        // Per-client response-type check: the full normalized combination must appear in the
        // client's registered response_types metadata. Token order is insignificant on both
        // sides ("code id_token" and "id_token code" are the same entry).
        if (!await apps.HasResponseTypeAsync(application, request.ResponseType, ct)) {
            throw new OAuthException(OAuthErrors.UnauthorizedClient, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.ResponseType });
        }

        return AdviseResult.Continue;
    }

    #endregion

}
