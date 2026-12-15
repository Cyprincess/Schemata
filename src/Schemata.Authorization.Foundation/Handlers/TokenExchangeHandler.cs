using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Handles the <c>urn:ietf:params:oauth:grant-type:token-exchange</c> grant type.
///     Authenticates the client, runs the <see cref="ITokenRequestAdvisor{TApp}" />
///     pipeline, then delegates to a keyed <see cref="ITokenExchangeHandler{TApp}" />
///     resolved by the exact <c>subject_token_type|requested_token_type</c> composite key,
///     per <seealso href="https://www.rfc-editor.org/rfc/rfc8693.html">RFC 8693: OAuth 2.0 Token Exchange</seealso>.
/// </summary>
public sealed class TokenExchangeHandler<TApp>(IClientAuthenticationService<TApp> client, IServiceProvider sp) : IGrantHandler
    where TApp : SchemataApplication
{
    #region IGrantHandler Members

    public string GrantType => GrantTypes.TokenExchange;

    /// <summary>
    ///     Processes a token exchange request by authenticating the client,
    ///     running the advisor pipeline, and routing to the keyed
    ///     <see cref="ITokenExchangeHandler{TApp}" /> registered for the exact
    ///     <c>subject_token_type|requested_token_type</c> composite. The subject-only
    ///     registration applies only when <see cref="TokenRequest.RequestedTokenType" />
    ///     is absent or a standard RFC 8693 §3 type; a custom requested type requires
    ///     its exact composite registration.
    /// </summary>
    /// <param name="request">Token exchange request.</param>
    /// <param name="headers">HTTP request headers for client authentication.</param>
    /// <param name="proof">The DPoP proof JWT accompanying the request, when present.</param>
    /// <param name="context">The dispatch's advisor context, shared with the request pipeline.</param>
    /// <param name="ct">A cancellation token.</param>
    public async Task<AuthorizationResult> HandleAsync(
        TokenRequest                       request,
        Dictionary<string, List<string?>>? headers,
        string?                            proof,
        AdviceContext                      context,
        CancellationToken                  ct
    ) {
        if (string.IsNullOrWhiteSpace(request.SubjectToken)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.SubjectToken });
        }

        if (string.IsNullOrWhiteSpace(request.SubjectTokenType)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.SubjectTokenType });
        }

        // RFC 8693 §2.1: actor_token and actor_token_type are paired — one present without the other
        // is malformed.
        if (!string.IsNullOrWhiteSpace(request.ActorToken) && string.IsNullOrWhiteSpace(request.ActorTokenType)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ActorTokenType });
        }

        if (!string.IsNullOrWhiteSpace(request.ActorTokenType) && string.IsNullOrWhiteSpace(request.ActorToken)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ActorToken });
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

        var standard = string.IsNullOrWhiteSpace(request.RequestedTokenType) || TokenTypeUris.IsStandard(request.RequestedTokenType);

        // A custom requested_token_type resolves only through its exact composite registration:
        // the subject-only profile would bypass the requested profile's trust and output policy.
        var compositeKey = $"{request.SubjectTokenType}|{request.RequestedTokenType ?? string.Empty}";
        var handler      = sp.GetKeyedService<ITokenExchangeHandler<TApp>>(compositeKey);
        if (handler is null && standard) {
            handler = sp.GetKeyedService<ITokenExchangeHandler<TApp>>(request.SubjectTokenType);
        }

        if (handler is null) {
            var parameter = standard ? Parameters.SubjectTokenType : Parameters.RequestedTokenType;
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = parameter });
        }

        var result = await handler.HandleAsync(application, request, null, context, ct);
        GrantCredentials.Attach(result, tokenContext.Binding, null);
        return result;
    }

    #endregion
}
