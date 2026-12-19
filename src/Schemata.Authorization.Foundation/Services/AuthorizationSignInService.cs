using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Abstractions;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;
using Schemata.Common.Errors;
using Schemata.Security.Skeleton.Services;
using Schemata.Security.Foundation.Internal;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Schemata.Entity.Repository;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Default transport-neutral sign-in issuer.</summary>
/// <typeparam name="TApp">Application entity type.</typeparam>
/// <typeparam name="TSecurity">The security entity type.</typeparam>
/// <typeparam name="TToken">Token entity type.</typeparam>
public sealed class AuthorizationSignInService<TApp, TSecurity, TToken>(
    IOptions<SchemataAuthorizationOptions> config,
    IOptions<JsonSerializerOptions>        json,
    TokenService<TSecurity>                issuer,
    IApplicationManager<TApp>              apps,
    ITokenStore<TToken>             tokens,
    IServiceProvider                       services,
    TimeProvider?                          time = null,
    IOpSessionService?                     sessions = null,
    IIdTokenResponseProtector?             idTokenProtection = null
) : IAuthorizationSignInService
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly IApplicationManager<TApp> _apps = apps;
    public async Task<AuthorizationSignInResponse> IssueAsync(
        ClaimsPrincipal                       principal,
        IDictionary<string, string?>?          properties,
        AuthorizationSignInResponseKind        kind,
        CancellationToken                     ct = default
    ) {
        ArgumentNullException.ThrowIfNull(principal);
        var items = properties is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?>(properties);
        if (kind != AuthorizationSignInResponseKind.Callback) {
            return await IssueAsync(principal, items, null, null, ct);
        }

        var redirectUri = items.GetValueOrDefault(Properties.RedirectUri);
        var responseMode = items.GetValueOrDefault(Properties.ResponseMode);
        if (string.IsNullOrWhiteSpace(redirectUri) || !ResponseModeService.IsSupported(responseMode)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST);
        }

        try {
            return await IssueAsync(principal, items, redirectUri, responseMode, ct);
        } catch (OAuthException error) {
            error.WithCallback(redirectUri, items.GetValueOrDefault(Properties.State), responseMode);
            throw;
        }
    }

    private async Task<AuthorizationSignInResponse> IssueAsync(
        ClaimsPrincipal principal,
        Dictionary<string, string?> items,
        string? redirectUri,
        string? responseMode,
        CancellationToken ct
    ) {
        var callback = redirectUri is not null;
        var ctx = new AdviceContext(services);

        var binding = items.TryGetValue(Properties.DpopJkt, out var dpopJkt) && !string.IsNullOrWhiteSpace(dpopJkt)
            ? new DpopBinding(dpopJkt) : null;
        var claimsRequest = ClaimsRequest.Parse(items.GetValueOrDefault(Properties.ClaimsRequest))
                         ?? ClaimsRequest.FromUserinfoRequest(items.GetValueOrDefault(Properties.UserinfoClaims));

        var carriedGrant = AuthorizationGrantContexts.Deserialize(items.GetValueOrDefault(Properties.GrantContext));


        var subject = principal.FindFirstValue(IdentityClaims.Subject);
        var client = principal.FindFirstValue(Claims.ClientId);
        var source = items.GetValueOrDefault(Properties.GrantType);
        var subjectKind = carriedGrant?.SubjectKind
                       ?? (source is not null && services.GetService<IGrantSubjectClassifier>() is { } classifier
                           ? classifier.Classify(source, subject, client, principal)
                           : null)
                       ?? AuthorizationGrantContexts.KindOf(subject, source);
        if (subjectKind == GrantSubjectKinds.EndUser
         && !string.IsNullOrWhiteSpace(subject)
         && services.GetService<ISubjectProvider>() is { } subjects
         && !await subjects.ValidateAsync(subject, ct)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        principal = new ClaimsPrincipal(principal.Identities.Select(value => value.Clone()));
        if (principal.Identity is not ClaimsIdentity identity) {
            throw new InvalidOperationException("Authorization sign-in service requires a principal with a ClaimsIdentity.");
        }

        items.TryGetValue(Properties.Scope, out var scope);
        items.TryGetValue(Properties.AuthorizationName, out var authorizationName);
        items.TryGetValue(Properties.SessionId, out var sid);
        if (!string.IsNullOrWhiteSpace(scope)) identity.AddClaim(new(Claims.Scope, scope));
        items.TryGetValue(Properties.Resources, out var resources);
        if (!string.IsNullOrWhiteSpace(resources)) identity.AddClaim(new(Claims.Resources, resources));
        if (!string.IsNullOrWhiteSpace(sid)) identity.AddClaim(new(Claims.SessionId, sid));

        // RFC 9396 §9.1: granted authorization details ride the access token as a top-level
        // JSON-array claim, tagged for the access token destination only.
        items.TryGetValue(Properties.AuthorizationDetails, out var authorizationDetails);
        if (!string.IsNullOrWhiteSpace(authorizationDetails)) {
            var claim = new Claim(Claims.AuthorizationDetails, authorizationDetails, JsonClaimValueTypes.Json) {
                Properties = { [ClaimDestinations.AccessToken] = Parameters.Token },
            };
            identity.AddClaim(claim);
        }

        var application = !string.IsNullOrWhiteSpace(client)
            ? await _apps.FindByClientIdAsync(client, ct)
            : null;
        if (!string.IsNullOrWhiteSpace(client) && application is null) {
            throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }
        if (application is not null && PairwiseSubjectPolicy.UsesPairwise(application.SubjectType, config.Value)
            && !PairwiseSubjectPolicy.IsAvailable(services, config.Value)) {
            throw new OAuthException(OAuthErrors.ServerError, SchemataResources.INTERNAL, code: 500);
        }
        var app = application?.CanonicalName;

        if (callback && sessions is not null) {
            sid = await sessions.IssueAsync(principal, subject, ct) ?? sid;
            if (!string.IsNullOrWhiteSpace(sid)) {
                items[Properties.SessionId] = sid;
                if (identity.FindFirst(Claims.SessionId) is { } currentSid
                    && !string.Equals(currentSid.Value, sid, StringComparison.Ordinal)) {
                    identity.RemoveClaim(currentSid);
                }

                if (!identity.HasClaim(claim => claim.Type == Claims.SessionId)) {
                    identity.AddClaim(new(Claims.SessionId, sid));
                }
            }
        }

        // Resolve the trusted authentication event after session/continuation identity is final,
        // then derive one claims snapshot that every advisor, property, and token row consumes.
        var inherited = carriedGrant;
        var claims = identity.Claims.ToList();
        var authentication = inherited?.Authentication;
        if (inherited is null) {
            var provider = services.GetService(typeof(IAuthenticationContextProvider)) as IAuthenticationContextProvider;
            authentication = provider is null
                ? AuthenticationContextExtensions.Read(claims)
                : await provider.GetContextAsync(new(new ClaimsIdentity(claims)), ct);
        }

        var grantScope = string.IsNullOrWhiteSpace(scope) ? inherited?.Scope : scope;
        var grant = inherited is null
            ? AuthorizationGrantContexts.Create(subject, grantScope, sid, source, authentication,
                items.GetValueOrDefault(Properties.GrantProfile))
            : AuthorizationGrantContexts.Narrow(inherited, grantScope, sid);
        if (inherited is null && subjectKind is not null) {
            grant.SubjectKind = subjectKind;
        }
        var issuance = new AuthorizationClaimContext {
            Grant = grant, RequestedClaims = claimsRequest, Dpop = binding,
            AccessResources = items.GetValueOrDefault(Properties.AccessResources)?.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        };
        // Every claims advisor observes the same resolved event; the authentication-context
        // advisor later owns destination tagging, not event selection.
        AuthenticationContextExtensions.Apply(claims, grant.Authentication, destinations: false);


        switch (await Advisor.For<IClaimsAdvisor>().RunAsync(ctx, claims, issuance, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when !callback && issuance.TokenResponse is { } handled:
                return new(handled, null);
            case AdviseResult.Handle:
                break;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.AccessDenied, AuthorizationResources.ACCESS_DENIED);
        }

        foreach (var claim in claims) {
            var destinations = new HashSet<string>();
            switch (await Advisor.For<IDestinationAdvisor>()
                                 .RunAsync(ctx, claim, destinations, principal, issuance, ct)) {
                case AdviseResult.Continue:
                case AdviseResult.Handle:
                    break;
                case AdviseResult.Block:
                default:
                    continue;
            }

            foreach (var destination in destinations) {
                claim.Properties[destination] = Parameters.Token;
            }
        }

        var access = claims.Where(claim => claim.Properties.ContainsKey(ClaimDestinations.AccessToken)).ToList();
        var id = claims.Where(claim => claim.Properties.ContainsKey(ClaimDestinations.IdentityToken)).ToList();
        if (callback && grant.NativeSessionKind == NativeSessionKinds.Online && sessions is not null) {
            // Establishment reuses the live slot generation or atomically replaces an expired or
            // invalidated one; the grant persists the generation it was born under, and
            // continuations must prove that exact generation.
            var authority = await sessions.EstablishOnlineAsync(subject, sid, ct);
            if (string.IsNullOrWhiteSpace(authority)) {
                throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
            }
            grant.OnlineSessionAuthority = authority;
        }

        AuthorizationSignInResponse response = redirectUri is not null && responseMode is not null
            ? new(null, await IssueCallbackAsync(
                redirectUri, responseMode, client, application, scope, subject, app, authorizationName, sid, grant,
                items, access, id, ctx, ct))
            : new(await IssueTokenAsync(
                application, subject, app, authorizationName, sid, scope, grant,
                source == GrantTypes.RefreshToken ? inherited ?? grant : grant,
                items, access, id, binding, ctx, ct), null);

        // Session participation is enlisted inside each publication transaction below, so the
        // logout fact commits or rolls back with the credentials it accompanies.
        return response;
    }

    private async Task<TokenResponse> IssueTokenAsync(
        TApp?                        application,
        string?                      subject,
        string?                      app,
        string?                      authorizationName,
        string?                      sid,
        string?                      scope,
        AuthorizationGrantContext    grant,
        AuthorizationGrantContext    refreshGrant,
        IDictionary<string, string?> items,
        List<Claim>                  access,
        List<Claim>                  id,
        DpopBinding?                 binding,
        AdviceContext                ctx,
        CancellationToken            ct
    ) {
        if (grant.NativeSessionKind == NativeSessionKinds.Online
            && (sessions is null
                || !await sessions.ValidateOnlineAsync(subject, sid, grant.OnlineSessionAuthority, ct))) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var issuedAt = _time.GetUtcNow();
        if (grant.ExpiresAt is { } elapsed && elapsed <= issuedAt) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // OIDC Registration §2: the client's registered id_token_signed_response_alg governs the
        // ID token's signature. It applies only when this operation actually issues an ID token;
        // OAuth-only grants and non-user grants sign everything with the primary selection.
        var issuesIdToken = grant.Profile == GrantProfiles.OpenIdConnect
                         && grant.SubjectKind == GrantSubjectKinds.EndUser;
        await using var signing = await issuer.BeginSigningAsync(
            issuesIdToken ? TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(application?.IdTokenSignedResponseAlg) : null, ct);
        var successors = new List<TToken>();
        var accessExpiresAt = Min(issuedAt + config.Value.AccessTokenLifetime, grant.ExpiresAt);
        var accessToken = SchemataAuthenticationHandler<TApp, TSecurity, TToken>.PrepareToken(
            issuer, signing, access, config.Value.AccessTokenFormat, issuedAt, accessExpiresAt,
            TokenTypes.AccessToken, subject, app, authorizationName, sid, grant);
        successors.Add(accessToken);
        var response = new TokenResponse {
            AccessToken = accessToken.ReferenceId!,
            TokenType   = binding is null ? Schemes.Bearer : Schemes.Dpop,
            ExpiresIn   = (int)(accessExpiresAt - issuedAt).TotalSeconds,
            Scope       = scope,
        };

        // RFC 9396 §7: the token response echoes the actual detail set the access token was
        // issued with, as a JSON array.
        if (items.TryGetValue(Properties.AuthorizationDetails, out var actualDetails)
         && !string.IsNullOrWhiteSpace(actualDetails)) {
            response.AuthorizationDetails = JsonSerializer.Deserialize<JsonElement>(actualDetails);
        }


        var createFamily = !grant.FamilyEstablished && !string.IsNullOrWhiteSpace(grant.Family);
        var grantType = items.TryGetValue(Properties.GrantType, out var storedGrantType) ? storedGrantType : null;
        if (await CanIssueRefreshAsync(application, grantType, refreshGrant.Scope, ct)) {
            var refreshExpiresAt = Min(issuedAt + config.Value.RefreshTokenLifetime, refreshGrant.ExpiresAt);
            if (refreshExpiresAt <= issuedAt) {
                throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
            }

            refreshGrant.Family ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            refreshGrant.ExpiresAt = refreshExpiresAt;
            createFamily = !refreshGrant.FamilyEstablished;
            refreshGrant.FamilyEstablished = true;

            grant.Family = refreshGrant.Family;
            grant.ExpiresAt = refreshExpiresAt;
            grant.FamilyEstablished = true;
            accessToken.Family = grant.Family;
            accessToken.GrantContext = AuthorizationGrantContexts.Serialize(grant);

            var refreshClaims = access;
            if (!string.Equals(grant.Scope, refreshGrant.Scope, StringComparison.Ordinal)) {
                refreshClaims = access.Where(claim => claim.Type != Claims.Scope).ToList();
                if (refreshGrant.Scope is { Length: > 0 } ceiling) {
                    refreshClaims.Add(new(Claims.Scope, ceiling));
                }
            }

            var refreshToken = SchemataAuthenticationHandler<TApp, TSecurity, TToken>.PrepareToken(
                issuer, signing, refreshClaims, config.Value.RefreshTokenFormat, issuedAt, refreshExpiresAt,
                TokenTypes.RefreshToken, subject, app, authorizationName, sid, refreshGrant);
            successors.Add(refreshToken);
            response.RefreshToken = refreshToken.ReferenceId;
        }

        if (items.TryGetValue(Properties.DeviceSecretToken, out var serializedSecret)
            && !string.IsNullOrWhiteSpace(serializedSecret)) {
            if (grant.NativeSessionKind == NativeSessionKinds.Offline && !grant.FamilyEstablished) {
                throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
            }

            var transfer = JsonSerializer.Deserialize<PreparedDeviceSecretTransfer>(
                serializedSecret, Common.SchemataJson.Default)
                ?? throw new InvalidOperationException("The prepared device secret could not be deserialized.");
            var preparedSecret = new TToken {
                Type          = transfer.Type,
                Status        = transfer.Status,
                Format        = transfer.Format,
                ReferenceId   = transfer.ReferenceId,
                Payload       = transfer.Payload,
                Application   = transfer.Application,
                Authorization = transfer.Authorization,
                Parent        = transfer.Parent,
                SessionId     = transfer.SessionId,
                DeviceId      = transfer.DeviceId,
                Family        = grant.Family,
                GrantContext  = AuthorizationGrantContexts.Serialize(grant),
                ExpireTime    = transfer.ExpireTime,
            };
            successors.Add(preparedSecret);
        }

        if (issuesIdToken) {
            var idClaims = WithSession(id, sid);

            if (items.TryGetValue(Properties.DeviceSecret, out var deviceSecret)
             && !string.IsNullOrWhiteSpace(deviceSecret)) {
                response.DeviceSecret = deviceSecret;
                idClaims = [..idClaims];
                idClaims.Add(new(Claims.DsHash, TokenService<TSecurity>.ComputeHash(deviceSecret, signing.Signing)));
            }

            var idExpiresAt = Min(issuedAt + config.Value.IdTokenLifetime, grant.ExpiresAt);
            var signedIdToken = SchemataAuthenticationHandler<TApp, TSecurity, TToken>.CreateIdToken(
                issuer, signing, items, idClaims, issuedAt, idExpiresAt, response.AccessToken, null);
            response.IdToken = application is not null && idTokenProtection is not null
                ? await idTokenProtection.ProtectAsync(application, signedIdToken, ct)
                : signedIdToken;
        }

        if (items.TryGetValue(Properties.IssuedTokenType, out var issuedType)
         && !string.IsNullOrWhiteSpace(issuedType)) {
            response.IssuedTokenType = issuedType;
        }

        RefreshTokenGrantTransfer? predecessorTransfer = null;
        if (items.TryGetValue(Properties.RefreshPredecessor, out var serializedPredecessor)
            && !string.IsNullOrWhiteSpace(serializedPredecessor)) {
            predecessorTransfer = JsonSerializer.Deserialize<RefreshTokenGrantTransfer>(
                serializedPredecessor, Common.SchemataJson.Default)
                ?? throw new InvalidOperationException("The refresh predecessor could not be deserialized.");
        }

        if (grant.ExpiresAt is { } finalDeadline && _time.GetUtcNow() >= finalDeadline) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        items.TryGetValue(Properties.AuthorizationCode, out var authorizationCode);

        async Task<bool> PublishWithStoreAsync(
            ITokenStore<TToken>       store,
            IApplicationManager<TApp> appsManager,
            IServiceProvider          scopeServices
        ) {
            if (predecessorTransfer is not null) {
                var predecessor = await store.FindByReferenceIdAsync(predecessorTransfer.ReferenceId, ct);
                if (predecessor is null
                 || (predecessorTransfer.Timestamp != Guid.Empty && predecessor.Timestamp != predecessorTransfer.Timestamp)) {
                    if (!string.IsNullOrWhiteSpace(predecessorTransfer.Family)) {
                        await store.InvalidateFamilyAsync(predecessorTransfer.Family, ct);
                    }
                    return false;
                }

                return await store.RotateFamilyAsync(predecessor, successors, ct,
                    (transaction, cancellation) => EnlistPublicationAsync(
                        transaction, successors, grant, subject, sid, app, authorizationCode,
                        store, appsManager, scopeServices, cancellation));
            }

            return grant.Family is null
                ? await PublishWithoutFamilyAsync(
                    successors, grant, subject, sid, app, authorizationCode,
                    store, appsManager, scopeServices, ct)
                : await store.PublishFamilyAsync(grant.Family, successors, createFamily, ct,
                    (transaction, cancellation) => EnlistPublicationAsync(
                        transaction, successors, grant, subject, sid, app, authorizationCode,
                        store, appsManager, scopeServices, cancellation));
        }

        async Task<bool> PublishOnceAsync() {
            foreach (var token in successors) {
                token.Status = TokenStatuses.Valid;
            }

            if (!string.IsNullOrWhiteSpace(authorizationCode)
             && services.GetService<IServiceScopeFactory>() is { } scopeFactory) {
                await using var publishScope = scopeFactory.CreateAsyncScope();
                var scopedTokens = publishScope.ServiceProvider.GetService<ITokenStore<TToken>>() ?? tokens;
                var scopedApps   = publishScope.ServiceProvider.GetService<IApplicationManager<TApp>>() ?? _apps;
                return await PublishWithStoreAsync(scopedTokens, scopedApps, publishScope.ServiceProvider);
            }

            return await PublishWithStoreAsync(tokens, _apps, services);
        }

        var published = string.IsNullOrWhiteSpace(authorizationCode)
            ? await PublishOnceAsync()
            : await TransientConflictRetry.ExecuteAsync(
                _ => PublishOnceAsync(),
                ex => ex is AbortedException aborted
                   && (SchemataTokenConflicts.IsConflict<TToken>(aborted)
                    || DatabaseErrorClassifier.IsTransientConflict(aborted)),
                ct);
        if (!published) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        if (!string.IsNullOrWhiteSpace(authorizationCode)) {
            var code = await tokens.FindByReferenceIdAsync(authorizationCode, ct);
            if (code?.Status == TokenStatuses.Revoked) {
                if (!string.IsNullOrWhiteSpace(grant.Family)) {
                    await tokens.InvalidateFamilyAsync(grant.Family, ct);
                }
                if (!string.IsNullOrWhiteSpace(authorizationName)) {
                    await tokens.RevokeByAuthorizationAsync(authorizationName, ct);
                } else {
                    foreach (var token in successors) {
                        if (token.Status != TokenStatuses.Revoked) {
                            await tokens.RevokeAsync(token, ct);
                        }
                    }
                }
            }
        }

        return response;
    }

    /// <summary>
    ///     Enlists the application lifecycle checks and — for an OpenID Connect grant with a
    ///     live subject, session, and application — the durable session-participation fact in
    ///     one publication unit of work, so credentials and logout tracking commit coherently.
    /// </summary>
    private static async Task EnlistPublicationAsync(
        IUnitOfWork                  transaction,
        IReadOnlyCollection<TToken>  published,
        AuthorizationGrantContext    grant,
        string?                      subject,
        string?                      sid,
        string?                      app,
        string?                      authorizationCode,
        ITokenStore<TToken>          store,
        IApplicationManager<TApp>    appsManager,
        IServiceProvider             scopeServices,
        CancellationToken            ct
    ) {
        if (!string.IsNullOrWhiteSpace(authorizationCode) && published.Count != 0) {
            var tokenRepository = scopeServices.GetRequiredService<IRepository<TToken>>();
            tokenRepository.Join(transaction);
            var codeRow = await tokenRepository.SingleOrDefaultAsync(
                q => q.Where(t => t.ReferenceId == authorizationCode), ct);
            if (codeRow?.Status == TokenStatuses.Revoked) {
                foreach (var token in published) {
                    token.Status = TokenStatuses.Revoked;
                    if (await tokenRepository.UpdateAsync(token, ct) != MutationResult.Applied) {
                        throw SchemataResourceErrors.PreconditionFailed<TToken>(
                            token.CanonicalName,
                            description: "A blocked revocation write vetoes the publication.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(grant.Family)) {
                    var marker = await tokenRepository.SingleOrDefaultAsync(
                        q => q.Where(t => t.FamilyKey == grant.Family
                                       && t.Type == SecurityConstants.TokenTypes.Family), ct);
                    if (marker is not null && marker.Status != SecurityConstants.Statuses.FamilyInvalidated) {
                        marker.Status = SecurityConstants.Statuses.FamilyInvalidated;
                        if (await tokenRepository.UpdateAsync(marker, ct) != MutationResult.Applied) {
                            throw SchemataResourceErrors.PreconditionFailed<TToken>(
                                marker.CanonicalName,
                                description: "A blocked family-marker invalidation vetoes the publication.");
                        }
                    }
                }
            } else if (codeRow is not null
                    && await tokenRepository.UpdateAsync(codeRow, ct) != MutationResult.Applied) {
                throw SchemataResourceErrors.Aborted<TToken>(codeRow.CanonicalName);
            }
        }

        if (published.Count != 0) {
            await appsManager.EnlistTokenPublicationAsync(transaction, published, ct);
        }
        if (grant.Profile == GrantProfiles.OpenIdConnect
            && !string.IsNullOrWhiteSpace(subject)
            && !string.IsNullOrWhiteSpace(sid)
            && !string.IsNullOrWhiteSpace(app)) {
            await store.EnlistParticipantAsync(transaction, subject, sid, app, ct);
        }
    }

    private static async Task<bool> PublishWithoutFamilyAsync(
        IReadOnlyCollection<TToken> prepared,
        AuthorizationGrantContext   grant,
        string?                     subject,
        string?                     sid,
        string?                     app,
        string?                     authorizationCode,
        ITokenStore<TToken>         store,
        IApplicationManager<TApp>   appsManager,
        IServiceProvider            scopeServices,
        CancellationToken           ct
    ) {
        if (prepared.Count == 0) {
            return true;
        }

        Task Enlist(IUnitOfWork transaction, CancellationToken cancellation) {
            return EnlistPublicationAsync(
                transaction, prepared, grant, subject, sid, app, authorizationCode,
                store, appsManager, scopeServices, cancellation);
        }

        if (prepared.Count == 1) {
            await store.CreateAsync(prepared.First(), ct, Enlist);
        } else {
            await store.CreateRangeAsync(prepared, ct, Enlist);
        }

        return true;
    }

    private async Task<bool> CanIssueRefreshAsync(TApp? application, string? source, string? scope, CancellationToken ct) {
        if (application is null || string.IsNullOrEmpty(source)) {
            return false;
        }

        var eligible = source switch {
            GrantTypes.RefreshToken => true,
            GrantTypes.ClientCredentials or GrantTypes.JwtBearer => false,
            _ => ScopeParser.Contains(scope, Scopes.OfflineAccess),
        };
        return eligible
            && await _apps.HasGrantTypeAsync(application, GrantTypes.RefreshToken, ct)
            && await _apps.HasPermissionAsync(application, PermissionPrefixes.Endpoint + Endpoints.Token, ct)
            && services.GetService<TokenEndpoint>() is not null
            && services.GetKeyedService<IGrantHandler>(GrantTypes.RefreshToken) is not null;
    }

    private async Task<AuthorizationCallbackResponse> IssueCallbackAsync(
        string                       redirectUri,
        string                       responseMode,
        string?                      client,
        TApp?                        application,
        string?                      scope,
        string?                      subject,
        string?                      app,
        string?                      authorizationName,
        string?                      sid,
        AuthorizationGrantContext    grant,
        IDictionary<string, string?> items,
        List<Claim>                  access,
        List<Claim>                  id,
        AdviceContext                ctx,
        CancellationToken            ct
    ) {
        if (!items.TryGetValue(Properties.ResponseType, out var responseType)
         || string.IsNullOrWhiteSpace(responseType)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, SchemataResources.NOT_EMPTY, new Dictionary<string, string?> { ["value"] = Parameters.ResponseType });
        }

        var responseTypes = responseType.Split(' ');
        var parameters = new Dictionary<string, string?>();
        if (items.TryGetValue(Properties.State, out var state) && state is not null) {
            parameters[Parameters.State] = state;
        }
        if (!string.IsNullOrWhiteSpace(config.Value.Issuer)) parameters[Claims.Issuer] = config.Value.Issuer;

        var issuedAt = _time.GetUtcNow();
        // The trusted grant envelope bounds every artifact this response publishes, mirroring
        // the token-endpoint path: an elapsed grant publishes nothing.
        if (grant.ExpiresAt is { } elapsed && elapsed <= issuedAt) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        string? at = null;

        // The negotiated algorithm applies only when this response carries an ID token;
        // a token-only callback signs with the primary selection. One shared context still
        // serves every token of a combined response.
        var issuesIdToken = responseTypes.Contains(ResponseTypes.IdToken)
                         && grant.Profile == GrantProfiles.OpenIdConnect
                         && grant.SubjectKind == GrantSubjectKinds.EndUser;
        var idTokenAlgorithm = issuesIdToken
            ? TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(application?.IdTokenSignedResponseAlg) : null;

        // A code-only callback mints no JWT; the signing selection resolves on the first
        // token-bearing branch and serves every token the response carries.
        SigningContext? signing = null;
        try {
            var prepared = new List<TToken>();
            if (responseTypes.Contains(ResponseTypes.Token)) {
                var expiresAt = Min(issuedAt + config.Value.AccessTokenLifetime, grant.ExpiresAt);
                signing ??= await issuer.BeginSigningAsync(idTokenAlgorithm, ct);
                var accessToken = SchemataAuthenticationHandler<TApp, TSecurity, TToken>.PrepareToken(
                    issuer, signing, access, config.Value.AccessTokenFormat, issuedAt, expiresAt,
                    TokenTypes.AccessToken, subject, app, authorizationName, sid, grant);
                if (accessToken.ReferenceId is not { } accessReference) {
                    throw new InvalidOperationException("The prepared access token has no reference identifier.");
                }
                prepared.Add(accessToken);
                at = accessReference;
                parameters[Parameters.AccessToken] = accessReference;
                parameters[Parameters.TokenType]   = Schemes.Bearer;
                parameters[Parameters.ExpiresIn]   = ((int)(expiresAt - issuedAt).TotalSeconds).ToString();
            }

            if (responseTypes.Contains(ResponseTypes.Code)) {
                var (codeEntity, codeReference) = PrepareAuthorizationCode(
                    client, scope, responseType, subject, app, grant, items);
                prepared.Add(codeEntity);
                parameters[Parameters.Code] = codeReference;
            }

            if (issuesIdToken) {
                var idExpiresAt = Min(issuedAt + config.Value.IdTokenLifetime, grant.ExpiresAt);
                signing ??= await issuer.BeginSigningAsync(idTokenAlgorithm, ct);
                var signedIdToken = SchemataAuthenticationHandler<TApp, TSecurity, TToken>.CreateIdToken(
                    issuer, signing, items, WithSession(id, sid), issuedAt, idExpiresAt, at,
                    parameters.GetValueOrDefault(Parameters.Code));
                parameters[Parameters.IdToken] = application is not null && idTokenProtection is not null
                    ? await idTokenProtection.ProtectAsync(application, signedIdToken, ct)
                    : signedIdToken;
            }

            if (prepared.Count == 1) {
                await tokens.CreateAsync(prepared[0], ct,
                    (transaction, cancellation) => EnlistPublicationAsync(
                        transaction, prepared, grant, subject, sid, app, null, tokens, _apps, services, cancellation));
            } else if (prepared.Count > 1) {
                await tokens.CreateRangeAsync(prepared, ct,
                    (transaction, cancellation) => EnlistPublicationAsync(
                        transaction, prepared, grant, subject, sid, app, null, tokens, _apps, services, cancellation));
            } else if (grant.Profile == GrantProfiles.OpenIdConnect
                && !string.IsNullOrWhiteSpace(subject)
                && !string.IsNullOrWhiteSpace(sid)
                && !string.IsNullOrWhiteSpace(app)) {
                await using var repository = services.GetRequiredService<IRepository<TToken>>();
                await using var transaction = repository.Begin(IsolationLevel.Serializable);
                await _apps.EnlistPublicationAsync(transaction, app, ct);
                await EnlistPublicationAsync(transaction, [], grant, subject, sid, app, null, tokens, _apps, services, ct);
                await transaction.CommitAsync(ct);
            }

            if (grant.Profile == GrantProfiles.OpenIdConnect
                && items.TryGetValue(Properties.SessionStateSalt, out var salt)
                && !string.IsNullOrWhiteSpace(salt)
                && !string.IsNullOrWhiteSpace(client)
                && SessionStateFormulator.OriginOf(redirectUri) is { } origin
                && services.GetService(typeof(Microsoft.AspNetCore.Http.IHttpContextAccessor))
                       is Microsoft.AspNetCore.Http.IHttpContextAccessor { HttpContext: { } http }
                && services.GetService(typeof(SessionStateFormulator)) is SessionStateFormulator formulator
                && services.GetService(typeof(IOptions<SessionManagementOptions>))
                       is IOptions<SessionManagementOptions> sessionManagement) {
                // Recompute from the final browser/session state: session issuance above may have
                // persisted a rotated opstate, and only the random salt crossed the interaction.
                var opUa = OpState.GetOrCreate(http, http.RequestServices.GetRequiredService<BrowserCookieNames>()
                                                         .Get(sessionManagement.Value.OpStateCookieName));
                var sessionState = formulator.Build(client, origin, opUa, salt);
                if (services.GetService<IAuthorizationResponseContext>() is { } responseContext) {
                    responseContext.SessionState = sessionState;
                }
                parameters[Parameters.SessionState] = sessionState;
            }

            return new(redirectUri, parameters, responseMode);
        } finally {
            if (signing is not null) {
                await signing.DisposeAsync();
            }
        }
    }

    private static DateTimeOffset Min(DateTimeOffset policy, DateTimeOffset? deadline) {
        return deadline is { } value && value < policy ? value : policy;
    }

    private static List<Claim> WithSession(List<Claim> claims, string? sid) {
        return string.IsNullOrWhiteSpace(sid)
               || claims.Any(claim => claim.Type == Claims.SessionId)
            ? claims
            : [..claims, new(Claims.SessionId, sid)];
    }

    private (TToken Entity, string Reference) PrepareAuthorizationCode(
        string?                      client,
        string?                      scope,
        string?                      responseType,
        string?                      subject,
        string?                      app,
        AuthorizationGrantContext    grant,
        IDictionary<string, string?> items
    ) {
        items.TryGetValue(Properties.RedirectUri, out var redirect);
        items.TryGetValue(Properties.Nonce, out var nonce);
        items.TryGetValue(Properties.CodeChallenge, out var challenge);
        items.TryGetValue(Properties.CodeChallengeMethod, out var method);
        items.TryGetValue(Properties.MaxAge, out var maxAge);
        items.TryGetValue(Properties.DpopJkt, out var dpopJkt);
        items.TryGetValue(Properties.AuthorizationName, out var authorizationName);
        items.TryGetValue(Properties.SessionId, out var sid);
        items.TryGetValue(Properties.Resources, out var resources);
        var request = new AuthorizeRequest {
            ClientId            = client,
            RedirectUri         = redirect,
            Scope               = scope,
            Nonce               = nonce,
            ResponseType        = responseType,
            CodeChallenge       = challenge,
            CodeChallengeMethod = method,
            DpopJkt             = dpopJkt,
            MaxAge              = maxAge,
        };
        if (!string.IsNullOrWhiteSpace(resources)) {
            request.Resource = resources.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        items.TryGetValue(Properties.AuthorizationDetails, out var authorizationDetails);
        request.AuthorizationDetails = authorizationDetails;
        items.TryGetValue(Properties.ClaimsRequest, out var claimsRequest);
        request.Claims = claimsRequest;

        // Persist the resolved original event with the code; code exchange inherits it directly.
        var payload = new AuthorizationCodePayload {
            Request = request,
            Grant   = grant,
        };

        var reference = issuer.CreateReference();
        var now       = _time.GetUtcNow().UtcDateTime;
        // The code lives no longer than the grant that carries it, matching the
        // token-endpoint issuance path.
        var expiresAt = now + config.Value.AuthorizationCodeLifetime;
        if (grant.ExpiresAt is { } deadline && deadline.UtcDateTime < expiresAt) {
            expiresAt = deadline.UtcDateTime;
        }

        var entity = new TToken {
            Type              = TokenTypes.AuthorizationCode,
            Status            = TokenStatuses.Valid,
            ReferenceId       = reference,
            Payload           = JsonSerializer.Serialize(payload, json.Value),
            Parent            = subject,
            ExpireTime        = expiresAt,
            Application       = app,
            Authorization     = authorizationName,
            SessionId         = sid,
            Family            = grant.Family,
            GrantContext      = AuthorizationGrantContexts.Serialize(grant),
        };
        return (entity, reference);
    }
}
