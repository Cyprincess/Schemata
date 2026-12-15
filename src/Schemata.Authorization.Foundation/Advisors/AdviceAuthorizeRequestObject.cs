using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Verifies and folds in a JAR <c>request</c> JWT, per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9101.html#section-4.1">
///         RFC 9101: JWT-Secured Authorization Request (JAR) §4.1: Request Object Construction
///     </seealso>
///     . Runs after the PAR <c>request_uri</c> advisor so the recovered query parameters
///     reach the JWT-bound client. A <c>dpop_jkt</c> recovered from the stored PAR payload is
///     the binding committed at the PAR endpoint: the request object may confirm the same
///     thumbprint, and is rejected when it carries a different one (RFC 9449 §10).
/// </summary>
public sealed class AdviceAuthorizeRequestObject<TApp, TSecurity>(
    IApplicationManager<TApp>              apps,
    RequestObjectReader<TApp, TSecurity>   reader,
    IOptions<JwtSecuredAuthorizationRequestsOptions> options
) : IAuthorizeRequestAdvisor<TApp>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
{
    public int Order => AdviceAuthorizeRequestObject.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        return AdviceAuthorizeRequestObject.ReadAsync(
            apps, reader, options.Value, authz, enforceOidcOuterParameters: true, ct);
    }
}

/// <summary>
///     Verifies and folds in a JAR <c>request</c> JWT on the pushed authorization request endpoint.
/// </summary>
public sealed class AdvicePushedAuthorizeRequestObject<TApp, TSecurity>(
    IApplicationManager<TApp>                        apps,
    RequestObjectReader<TApp, TSecurity>             reader,
    IOptions<JwtSecuredAuthorizationRequestsOptions> options
) : IPushedAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
{
    public int Order => AdviceAuthorizeRequestObject.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        return AdviceAuthorizeRequestObject.ReadAsync(
            apps, reader, options.Value, authz, enforceOidcOuterParameters: false, ct);
    }
}

public static class AdviceAuthorizeRequestObject
{
    public const int DefaultOrder = AdviceAuthorizeClientAndRedirect.DefaultOrder - 1_000;

    internal static async Task<AdviseResult> ReadAsync<TApp, TSecurity>(
        IApplicationManager<TApp>              apps,
        RequestObjectReader<TApp, TSecurity>   reader,
        JwtSecuredAuthorizationRequestsOptions options,
        AuthorizeContext<TApp>                 authz,
        bool                                   enforceOidcOuterParameters,
        CancellationToken                      ct
    )
        where TApp : SchemataApplication
        where TSecurity : SchemataSecurity, new() {
        var request = authz.Request;
        if (request is null) {
            return AdviseResult.Continue;
        }

        var application = authz.Application ?? await apps.FindByClientIdAsync(request.ClientId, ct);
        var requireSigned = options.RequireForAllClients
                          || application?.RequireSignedRequestObject == true;

        if (string.IsNullOrWhiteSpace(request.Request)) {
            if (requireSigned) {
                throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.Request });
            }

            return AdviseResult.Continue;
        }

        if (application is null) {
            throw new OAuthException(OAuthErrors.InvalidRequestObject, AuthorizationResources.INVALID_REQUEST_OBJECT);
        }

        authz.Application = application;

        // The reader overwrites target parameters with the object's claims, dropping the
        // PAR-stored dpop_jkt when the object omits it; only PAR-resolved request URIs carry a
        // trusted server-side binding.
        var bound = authz.ResolvedParRequestUri is not null ? request.DpopJkt : null;

        await reader.ReadAsync(request.Request, application, request, enforceOidcOuterParameters, ct);

        if (!string.IsNullOrWhiteSpace(bound)) {
            if (string.IsNullOrWhiteSpace(request.DpopJkt)) {
                request.DpopJkt = bound;
            } else if (!string.Equals(request.DpopJkt, bound, StringComparison.Ordinal)) {
                throw new OAuthException(OAuthErrors.InvalidDpopProof, AuthorizationResources.DPOP_JKT_MISMATCH);
            }
        }

        authz.ResolvedRequestObject = request.Request;

        return AdviseResult.Continue;
    }
}
