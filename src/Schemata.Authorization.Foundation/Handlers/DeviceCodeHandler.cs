using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Handles the <c>urn:ietf:params:oauth:grant-type:device_code</c> grant type.
///     Validates the device code token, runs the
///     <see cref="IDeviceCodeExchangeAdvisor{TApp}" /> pipeline, enforces
///     scope constraints, and revokes the device code on success,
///     per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc8628.html#section-3.4">
///         RFC 8628: OAuth 2.0 Device Authorization
///         Grant §3.4: Device Access Token Request
///     </seealso>
///     .
/// </summary>
public sealed class DeviceCodeHandler<TApp, TToken>(
    IClientAuthenticationService<TApp> client,
    ITokenStore<TToken>                tokens,
    IOptions<JsonSerializerOptions>    json
) : IGrantHandler
    where TApp : SchemataApplication
    where TToken : SchemataToken, new()
{
    #region IGrantHandler Members

    public string GrantType => GrantTypes.DeviceCode;

    /// <summary>
    ///     Polls for device authorization completion and, when the device code
    ///     is in the <see cref="TokenStatuses.Authorized" /> state, issues tokens
    ///     and revokes the device code to prevent replay,
    ///     per
    ///     <seealso href="https://www.rfc-editor.org/rfc/rfc8628.html#section-3.4">
    ///         RFC 8628: OAuth 2.0 Device Authorization
    ///         Grant §3.4: Device Access Token Request
    ///     </seealso>
    ///     .
    /// </summary>
    /// <param name="request">Token request containing the device code.</param>
    /// <param name="headers">HTTP request headers for client authentication.</param>
    /// <param name="proof">The raw DPoP proof header value extracted by the endpoint.</param>
    /// <param name="context">The dispatch's advisor context, shared with the request pipeline.</param>
    /// <param name="ct">A cancellation token.</param>
    public async Task<AuthorizationResult> HandleAsync(
        TokenRequest                       request,
        Dictionary<string, List<string?>>? headers,
        string?                            proof,
        AdviceContext                      context,
        CancellationToken                  ct
    ) {
        if (string.IsNullOrWhiteSpace(request.DeviceCode)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.DeviceCode });
        }

        var application = (await client.AuthenticateAsync(null, ClientAuthenticationForm.Build(
                                                              request.ClientId, request.ClientSecret,
                                                              request.ClientAssertion, request.ClientAssertionType), headers, ct))?.Application;
        if (string.IsNullOrWhiteSpace(application?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        var tokenContext = new TokenRequestContext<TApp> {
            Request     = request,
            Application = application,
            Proof       = proof,
        };

        switch (await Advisor.For<ITokenRequestAdvisor<TApp>>()
                             .RunAsync(context, tokenContext, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when tokenContext.Result is { } granted:
                GrantCredentials.Attach(granted, tokenContext.Binding, null);
                return granted;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        var token = await tokens.FindByReferenceIdAsync(request.DeviceCode, ct);
        if (token is null) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }


        var exchange = new DeviceCodeExchangeContext<TApp> {
            Request     = request,
            Application = application,
            Token       = token,
        };

        switch (await Advisor.For<IDeviceCodeExchangeAdvisor<TApp>>()
                             .RunAsync(context, exchange, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when exchange.Result is { } granted:
                GrantCredentials.Attach(granted, tokenContext.Binding, null);
                return granted;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.AccessDenied, AuthorizationResources.ACCESS_DENIED);
        }
        var original = AuthorizationGrantContexts.Deserialize(token.GrantContext);
        if (original is null || !string.Equals(original.Subject, token.Parent, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        if (string.IsNullOrWhiteSpace(token.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var clear = token.Payload;

        var payload = JsonSerializer.Deserialize<DeviceCodePayload>(clear, json.Value);
        if (payload is null) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var scope = payload.Scope;
        if (!string.IsNullOrWhiteSpace(request.Scope)) {
            if (!request.Scopes.IsSubsetOf(ScopeParser.Parse(payload.Scope))) {
                throw new OAuthException(OAuthErrors.InvalidScope, AuthorizationResources.INVALID_SCOPE);
            }

            scope = request.Scope;
        }

        // device codes are single-use; redeem atomically on successful exchange.
        // See RFC 8628 §3.4.
        if (!await tokens.TryRedeemAsync(token, ct)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var subject = token.Parent;
        if (string.IsNullOrWhiteSpace(subject)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var grant = AuthorizationGrantContexts.Narrow(original, scope, token.SessionId);

        var claims = new List<Claim> {
            new(IdentityClaims.Subject, subject),
            new(Claims.ClientId, application.ClientId),
        };

        var identity = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemataAuthorizationSchemes.Bearer));
        var result = AuthorizationResult.SignIn(identity, new() {
            [Properties.GrantType]         = GrantTypes.DeviceCode,
            [Properties.Scope]             = scope,
            [Properties.Resources]         = request.Resource is { Count: > 0 } ? string.Join(" ", request.Resource) : null,
            [Properties.AuthorizationName] = token.Authorization,
            [Properties.SessionId]         = token.SessionId,
            [Properties.GrantContext]      = AuthorizationGrantContexts.Serialize(grant),
        });
        GrantCredentials.Attach(result, tokenContext.Binding, null);
        return result;
    }

    #endregion
}
