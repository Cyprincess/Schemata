using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Resolves external client-registered <c>request_uri</c> references into inline request
///     objects before PAR resolution. Does not populate <see cref="AuthorizeContext{TApplication}.ResolvedParRequestUri" />.
/// </summary>
public sealed class AdviceAuthorizeExternalRequestUri<TApp>(
    IApplicationManager<TApp> apps,
    IOptions<PushedAuthorizationRequestsOptions> par,
    IExternalRequestObjectResolver? external = null
) : IAuthorizeRequestAdvisor<TApp>
    where TApp : SchemataApplication
{
    public int Order => AdviceAuthorizeExternalRequestUri.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        var request = authz.Request;
        var raw     = request?.RequestUri;
        if (external is null || string.IsNullOrWhiteSpace(raw)) {
            return AdviseResult.Continue;
        }

        if (!string.IsNullOrWhiteSpace(request?.Request)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST_OBJECT);
        }

        if (raw.StartsWith(RequestUriPrefixes.Par, StringComparison.Ordinal)) {
            return AdviseResult.Continue;
        }

        if (string.IsNullOrWhiteSpace(request?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ClientId });
        }

        var application = authz.Application ?? await apps.FindByClientIdAsync(request.ClientId, ct);
        if (par.Value.RequireForAllClients || application?.RequirePushedAuthorizationRequests == true) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY,
                new Dictionary<string, string?> { ["value"] = Parameters.RequestUri });
        }
        if (application is null
            || !Uri.TryCreate(raw, UriKind.Absolute, out var externalUri)) {
            throw new OAuthException(OAuthErrors.InvalidRequestUri, AuthorizationResources.INVALID_REQUEST_URI);
        }

        var assertion = await external.ResolveAsync(application, externalUri, ct);
        request.Request = assertion;
        authz.Application = application;
        authz.ResolvedRequestUri = raw;
        return AdviseResult.Continue;
    }
}

/// <summary>Order constants for <see cref="AdviceAuthorizeExternalRequestUri" />.</summary>
public static class AdviceAuthorizeExternalRequestUri
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = AdviceAuthorizeRequestUri.DefaultOrder - 1_000;
}
