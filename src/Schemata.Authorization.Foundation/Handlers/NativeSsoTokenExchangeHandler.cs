using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

public sealed class NativeSsoTokenExchangeHandler<TApp, TAuth, TSecurity, TToken> : ITokenExchangeHandler<TApp>
    where TApp : SchemataApplication
    where TAuth : SchemataAuthorization
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    private readonly ITokenStore<TToken> _tokens;
    private readonly TokenService<TSecurity> _issuer;
    private readonly IApplicationManager<TApp> _apps;
    private readonly SchemataAuthorizationOptions _options;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly IOpSessionService? _sessions;
    private readonly IAuthorizationManager<TAuth> _authorizations;
    private readonly IConsentModelProvider _consent;

    public NativeSsoTokenExchangeHandler(
        ITokenStore<TToken>             tokens,
        TokenService<TSecurity>         issuer,
        IApplicationManager<TApp>              apps,
        IOptions<SchemataAuthorizationOptions> options,
        IServiceProvider                       services,
        IAuthorizationManager<TAuth>           authorizations,
        IConsentModelProvider                  consent,
        TimeProvider?                          time = null,
        IOpSessionService?                     sessions = null
    ) {
        _tokens  = tokens;
        _issuer  = issuer;
        _apps    = apps;
        _options = options.Value;
        _services = services;
        _sessions = sessions;
        _time    = time ?? TimeProvider.System;
        _authorizations = authorizations;
        _consent = consent;
    }

    public string SubjectTokenType => TokenTypeUris.IdToken;

    public async Task<AuthorizationResult> HandleAsync(
        TApp              application,
        TokenRequest      request,
        ClaimsPrincipal?  principal,
        AdviceContext     context,
        CancellationToken ct
    ) {
        // §4.1: profile inputs are exact.
        if (!string.Equals(request.SubjectTokenType, TokenTypeUris.IdToken, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.SubjectTokenType });
        }

        if (!string.Equals(request.ActorTokenType, TokenTypeUris.DeviceSecret, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.ActorTokenType });
        }

        var requested = string.IsNullOrWhiteSpace(request.RequestedTokenType)
            ? TokenTypeUris.AccessToken
            : request.RequestedTokenType;
        if (!string.Equals(requested, TokenTypeUris.AccessToken, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.RequestedTokenType });
        }

        if (request.Audience is not { Count: 1 }
         || !string.Equals(request.Audience.First(), _options.Issuer, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        if (!string.IsNullOrWhiteSpace(request.Scope) && !request.Scopes.Contains(Scopes.OpenId)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = Parameters.Scope });
        }

        if (string.IsNullOrWhiteSpace(request.ActorToken) || string.IsNullOrWhiteSpace(request.SubjectToken)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ActorToken });
        }

        // §4.3 step 1: device_secret valid.
        var now = _time.GetUtcNow().UtcDateTime;
        var deviceToken = await _tokens.FindByReferenceIdAsync(request.ActorToken, ct);
        if (deviceToken is null
         || deviceToken.Type != TokenTypes.DeviceSecret
         || deviceToken.Status != TokenStatuses.Valid
         || (deviceToken.ExpireTime is { } expires && expires <= now)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }
        var sourceContext = AuthorizationGrantContexts.Deserialize(deviceToken.GrantContext);
        if (sourceContext is null || sourceContext.Profile != GrantProfiles.OpenIdConnect
            || sourceContext.SubjectKind != GrantSubjectKinds.EndUser
            || string.IsNullOrWhiteSpace(application.CanonicalName)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // §4.3 step 2: id_token signature verified; lifetime intentionally NOT checked.
        var (idPrincipal, _, _, algorithm) = await _issuer.ValidateTokenAsync(request.SubjectToken, audience: null, lifetime: false);
        if (idPrincipal is null || string.IsNullOrWhiteSpace(algorithm)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var aud = idPrincipal.FindFirstValue(Claims.Audience);
        if (string.IsNullOrWhiteSpace(aud)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var source = await _apps.FindByClientIdAsync(aud, ct);
        if (source is null || string.IsNullOrWhiteSpace(source.CanonicalName)
            || !string.Equals(deviceToken.Application, source.CanonicalName, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // §4.3 step 3: ds_hash matches the algorithm of the presented ID token.
        var expected  = TokenService<TSecurity>.ComputeHash(request.ActorToken, algorithm);
        var presented = idPrincipal.FindFirstValue(Claims.DsHash);
        if (!string.Equals(expected, presented, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // §4.3 step 4: the ID token sid must match the device-secret session and remain active.
        var sid = idPrincipal.FindFirstValue(Claims.SessionId);
        if (string.IsNullOrWhiteSpace(sid)
            || !string.Equals(sid, deviceToken.SessionId, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var subject = sourceContext.Subject;
        var issuedSubject = idPrincipal.FindFirstValue(IdentityClaims.Subject);
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(issuedSubject)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        if (!string.Equals(issuedSubject, subject, StringComparison.Ordinal)) {
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new(Claims.ClientId, aud)]));
            var pairwise = _services.GetService<IPairwiseSubjectTranslator>();
            if (pairwise is null || !string.Equals(await pairwise.ToCanonicalAsync(issuedSubject, caller, ct), subject, StringComparison.Ordinal)) {
                throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
            }
        }

        var sessionActive = sourceContext.NativeSessionKind switch {
            NativeSessionKinds.Online => _sessions is not null
                && await _sessions.ValidateOnlineAsync(subject, sid, sourceContext.OnlineSessionAuthority, ct),
            NativeSessionKinds.Offline => sourceContext is { FamilyEstablished: true, Family: { } family }
                && string.Equals(deviceToken.Family, family, StringComparison.Ordinal)
                && await _tokens.IsFamilyActiveAsync(family, ct),
            var _ => false,
        };
        if (!sessionActive) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var provider = _services.GetService<ISubjectProvider>();
        if (provider is not null && !await provider.ValidateAsync(subject, ct)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // §4.3 step 5: both source and target clients registered the device_sso scope.
        if (!await _apps.HasScopeAsync(source, Scopes.DeviceSso, ct)
         || !await _apps.HasScopeAsync(application, Scopes.DeviceSso, ct)) {
            throw new OAuthException(OAuthErrors.UnauthorizedClient, AuthorizationResources.UNAUTHORIZED_GRANT_TYPE);
        }

        var requestedScope = string.IsNullOrWhiteSpace(request.Scope) ? sourceContext.Scope : request.Scope;
        var requestedScopes = string.IsNullOrWhiteSpace(request.Scope) ? ScopeParser.Parse(sourceContext.Scope) : request.Scopes;
        if (!requestedScopes.IsSubsetOf(ScopeParser.Parse(application.Scope))) {
            throw new OAuthException(OAuthErrors.InvalidScope, AuthorizationResources.INVALID_SCOPE);
        }
        var approved = _consent.Resolve(application, new() { Scope = requestedScope }) == ConsentModel.Implicit;
        if (!approved) {
            await foreach (var authorization in _authorizations.ListAsync(subject, application.CanonicalName, ct)) {
                if (authorization.Status == TokenStatuses.Valid
                    && authorization.Type is AuthorizationTypes.AdHoc or AuthorizationTypes.Permanent
                    && requestedScopes.IsSubsetOf(ScopeParser.Parse(authorization.Scopes))) {
                    approved = true;
                    break;
                }
            }
        }
        if (!approved) throw new OAuthException(OAuthErrors.InteractionRequired, AuthorizationResources.USER_CONSENT_REQUIRED);

        if (!string.Equals(sourceContext.Subject, subject, StringComparison.Ordinal)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }
        if (string.IsNullOrWhiteSpace(deviceToken.Family)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }
        sourceContext.Family = deviceToken.Family;
        sourceContext.FamilyEstablished = true;

        var grant = AuthorizationGrantContexts.Narrow(
            sourceContext,
            requestedScope,
            sid);

        var clientId = application.ClientId ?? throw new InvalidOperationException("Application client_id is missing.");
        var identity = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, subject),
            new(Claims.ClientId, clientId),
        ], SchemataAuthorizationSchemes.Bearer));
        return AuthorizationResult.SignIn(identity, new() {
            [Properties.GrantType]      = GrantTypes.TokenExchange,
            [Properties.Scope]          = requestedScope,
            [Properties.Resources]      = request.Resource is { Count: > 0 } ? string.Join(" ", request.Resource) : null,
            [Properties.SessionId]      = sid,
            [Properties.GrantContext]   = AuthorizationGrantContexts.Serialize(grant),
            [Properties.IssuedTokenType] = TokenTypeUris.AccessToken,
        });
    }

}