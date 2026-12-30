using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Pushed Authorization Request endpoint handler, per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9126.html#section-3.1">
///         RFC 9126: OAuth 2.0 Pushed Authorization Requests §3.1: Client Construction
///     </seealso>
///     and
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9126.html#section-3.2">
///         §3.2: Server Processing
///     </seealso>
///     .
/// </summary>
public sealed class ParHandler<TApp, TToken>(
    Schemata.Authorization.Skeleton.Managers.IApplicationManager<TApp> applications,
    IClientAuthenticationService<TApp>     client,
    ITokenStore<TToken>             tokens,
    IOptions<SchemataAuthorizationOptions> server,
    IOptions<PushedAuthorizationRequestsOptions> options,
    IOptions<JsonSerializerOptions>        json,
    TimeProvider?                          time = null
) : ParEndpoint
    where TApp : SchemataApplication
    where TToken : SchemataToken, new()
{
    private static readonly HashSet<string> JarFormParameters = new(StringComparer.Ordinal) {
        Parameters.Request,
        Parameters.ClientId,
        Parameters.ClientSecret,
        Parameters.ClientAssertionType,
        Parameters.ClientAssertion,
    };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public override async Task<AuthorizationResult> ParAsync(
        AuthorizeRequest                  request,
        Dictionary<string, List<string?>> form,
        Dictionary<string, List<string?>>? headers,
        AdviceContext                      context,
        CancellationToken                  ct
    ) {
        try {
            if (context.ServiceProvider.GetService<AuthorizeEndpoint>() is null) {
                throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.REQUEST_URI_NOT_SUPPORTED);
            }

            if (!string.IsNullOrWhiteSpace(request.RequestUri)) {
                throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.RequestUri });
            }

            if (!string.IsNullOrWhiteSpace(request.Request) && form.Keys.Any(key => !JarFormParameters.Contains(key))) {
                throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST_OBJECT);
            }



            var application = (await client.AuthenticateAsync(null, form, headers, ct,
                CanonicalIssuer.Combine(server.Value.Issuer, Endpoints.Par)))?.Application;
            if (string.IsNullOrWhiteSpace(application?.ClientId)) {
                throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
            }

            if (!string.IsNullOrWhiteSpace(request.ClientId)
                && !string.Equals(request.ClientId, application.ClientId, StringComparison.Ordinal)) {
                throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
            }

            request.ClientId = application.ClientId;

            var authz = new AuthorizeContext<TApp> {
                Request     = request,
                Application = application,
                DpopProof   = DpopProof.FromHeaders(headers).Value,
            };

            switch (await Advisor.For<IPushedAuthorizeAdvisor<TApp>>().RunAsync(context, authz, ct)) {
                case AdviseResult.Continue:
                    break;
                case AdviseResult.Handle when authz.Result is { } handled:
                    return handled;
                case AdviseResult.Block:
                default:
                    throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.ACCESS_DENIED);
            }


            if (authz.RedirectUri is null || authz.ResponseMode is null
             || authz.Request is not { GrantProfile: not null } admitted) {
                throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST);
            }

            if (admitted.Resource is not null && !context.ServiceProvider.GetServices<IPushedAuthorizeAdvisor<TApp>>()
                    .Any(advisor => advisor is AdviceAuthorizeResource<TApp>)) {
                admitted.Resource = null;
            }

            var now        = _time.GetUtcNow().UtcDateTime;
            var expiry     = now + options.Value.Lifetime;
            var random     = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
            var requestUri = RequestUriPrefixes.Par + random;

            var token = new TToken {
                Application    = SecurityParents.Application(application),
                Provider       = TokenTypes.ParRequest,
                Type           = TokenTypes.ParRequest,
                Status         = TokenStatuses.Valid,
                Format         = TokenFormats.Reference,
                ReferenceId    = random,
                Payload        = JsonSerializer.Serialize(admitted, json.Value),
                ExpireTime     = expiry,
            };
            await tokens.CreateAsync(token, ct,
                (transaction, cancellation) => applications.EnlistTokenPublicationAsync(transaction, [token], cancellation));
            return AuthorizationResult.Content(new PushedAuthorizationResponse {
                RequestUri = requestUri,
                ExpiresIn  = (int)options.Value.Lifetime.TotalSeconds,
            });
        } catch (OAuthException error) {
            var projected = error.WithCallback(null, null, null);
            projected.OmitErrorParameters = false;
            throw projected;
        }
    }
}

