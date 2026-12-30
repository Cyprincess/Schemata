using System.Collections.Generic;
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Resolves a pushed authorization request by its <c>request_uri</c> handle,
///     per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9126.html#section-4">
///         RFC 9126: OAuth 2.0 Pushed Authorization Requests §4: Authorization Request
///     </seealso>
///     . Runs first in the authorize pipeline so the recovered parameters reach the rest of
///     the advisors and the grant handler. Enforces
///     <see cref="PushedAuthorizationRequestsOptions.RequireForAllClients" /> when
///     no <c>request_uri</c> is present.
/// </summary>
public sealed class AdviceAuthorizeRequestUri<TApp, TToken>(
    IApplicationManager<TApp>              apps,
    ITokenStore<TToken>                    tokens,
    IOptions<PushedAuthorizationRequestsOptions> options,
    IOptions<JsonSerializerOptions>        json,
    TimeProvider?                          time = null
) : IAuthorizeRequestAdvisor<TApp>
    where TApp : SchemataApplication
    where TToken : SchemataToken, new()
{

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public int Order => AdviceAuthorizeRequestUri.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        if (authz.ResolvedRequestUri is not null) {
            if (options.Value.RequireForAllClients || authz.Application?.RequirePushedAuthorizationRequests == true) {
                throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.RequestUri });
            }

            return AdviseResult.Continue;
        }

        var request = authz.Request;
        var raw     = request?.RequestUri;

        if (!string.IsNullOrWhiteSpace(raw) && !string.IsNullOrWhiteSpace(request?.Request)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST_OBJECT);
        }

        if (string.IsNullOrWhiteSpace(raw)) {
            var requiredApplication = await apps.FindByClientIdAsync(request?.ClientId, ct);

            if (options.Value.RequireForAllClients
                || requiredApplication?.RequirePushedAuthorizationRequests == true) {
                throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.RequestUri });
            }

            return AdviseResult.Continue;
        }

        if (!raw.StartsWith(RequestUriPrefixes.Par, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.RequestUriNotSupported, AuthorizationResources.REQUEST_URI_NOT_SUPPORTED);
        }

        if (string.IsNullOrWhiteSpace(request?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ClientId });
        }

        var application = await apps.FindByClientIdAsync(request.ClientId, ct);
        if (application is null) {
            throw new OAuthException(OAuthErrors.InvalidRequestUri, AuthorizationResources.INVALID_REQUEST_URI);
        }

        authz.Application = application;

        var reference = raw[RequestUriPrefixes.Par.Length..];
        var stored = await tokens.FindByReferenceIdAsync(reference, ct);
        if (stored is not { Payload: { Length: > 0 } payload }
            || stored.Type != TokenTypes.ParRequest
            || !string.Equals(stored.Status, TokenStatuses.Valid, StringComparison.Ordinal)
            || stored.ExpireTime <= _time.GetUtcNow().UtcDateTime
            || !string.Equals(stored.Application, SecurityParents.Application(application), StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidRequestUri, AuthorizationResources.INVALID_REQUEST_URI);
        }

        if (!options.Value.AllowRequestUriReplay) {
            if (!await tokens.TryRedeemAsync(stored, ct)) {
                throw new OAuthException(OAuthErrors.InvalidRequestUri, AuthorizationResources.INVALID_REQUEST_URI);
            }
        }

        var parsed = JsonSerializer.Deserialize<AuthorizeRequest>(payload, json.Value);
        if (parsed is null || !string.Equals(parsed.ClientId, request.ClientId, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidRequestUri, AuthorizationResources.INVALID_REQUEST_URI);
        }

        parsed.RequestUri           = raw;
        authz.Request               = parsed;
        authz.ResolvedRequestUri    = raw;
        authz.ResolvedParRequestUri = raw;

        return AdviseResult.Continue;
    }
}

/// <summary>Order constants for <see cref="AdviceAuthorizeRequestUri" />.</summary>
public static class AdviceAuthorizeRequestUri
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = AdviceAuthorizeClientAndRedirect.DefaultOrder - 2_000;
}