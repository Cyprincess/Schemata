using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Dynamic client registration endpoint implementation, per
///     <seealso href="https://openid.net/specs/openid-connect-registration-1_0.html">
///         OpenID Connect Dynamic Client Registration 1.0 §3: Client Registration Endpoint
///     </seealso>
///     .
/// </summary>
public sealed class RegisterHandler<TApp, TSecurity, TToken>(
    IApplicationManager<TApp>              apps,
    ITokenStore<TToken>                    tokens,
    TokenService<TSecurity>                issuer,
    IOptions<SchemataAuthorizationOptions> options,
    IHttpClientFactory                     http,
    ISecurityStore<TSecurity>              securities,
    IApplicationSecurityMetadataStore      securityMetadata,
    ISecretVerifier                        verifier,
    IOptions<JsonSerializerOptions>        json,
    ISoftwareStatementValidator?           softwareStatements = null,
    IInitialAccessTokenValidator?          initialAccess      = null,
    TimeProvider?                          time               = null
) : RegisterEndpoint
    where TApp : SchemataApplication, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region RegisterEndpoint Members

    public override async Task<RegistrationResponse> HandleAsync(
        RegisterRequest   request,
        string?           bearerToken,
        AdviceContext     context,
        CancellationToken ct
    ) {
        // The plaintext secret lives only inside this call: a field would leak the previous
        // registration's secret to the next caller whenever the handler survives across
        // requests (scoped or singleton lifetime).
        string? plainSecret = null;

        // Soft deny: no host-supplied validator means no initial access token is trusted, so
        // anonymous and token-bearing registration requests alike are rejected.
        var approved = initialAccess is not null && await initialAccess.ValidateAsync(bearerToken, ct);
        if (!approved) {
            // RFC 7591 §3.2.2 / RFC 6750 §3: unauthorized registration is rejected with 401 + a Bearer challenge.
            var unauthorized = new OAuthException(
                OAuthErrors.InvalidToken,
                AuthorizationResources.REGISTRATION_INITIAL_ACCESS_TOKEN_INVALID,
                code: (int)System.Net.HttpStatusCode.Unauthorized
            ) { Headers = new Dictionary<string, string> {
                    ["WWW-Authenticate"] = "Bearer",
                },
            };
            throw unauthorized;
        }

        request = await PrepareRequestAsync(request, ct);
        PairwiseSubjectPolicy.ValidateRegistration(request.SubjectType, context.ServiceProvider, options.Value);

        var application = await RegistrationMetadataMapper.ToApplicationAsync<TApp>(
            request, options, http, ct);
        application.CreateTime = _time.GetUtcNow().UtcDateTime;

        await RunRequestAdvisorsAsync(context, request, application, ct);

        await ValidateResponseAlgorithmsAsync(application, ct);

        await using var transaction = apps.BeginProvisioning();
        var created = await apps.CreateAsync(application, transaction, ct);
        if (created is null || string.IsNullOrWhiteSpace(created.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata,
                AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }
        await securityMetadata.ReplaceAsync(created, request, transaction, ct);
        var clientId = created.ClientId;
        if (RequiresClientSecret(created)) {
            plainSecret = await StageClientSecretAsync(created, clientId, transaction, ct);
        }

        var reference = issuer.CreateReference();
        await tokens.CreateAsync(CreateRegistrationToken(created, reference), transaction, ct);

        var response = BuildWriteResponse(created, clientId, request, plainSecret, reference);
        await RunWriteResponseAdvisorsAsync(context, created, response, ct);
        var committed = false;
        ObserveCommit(transaction, () => committed = true);
        try {
            await transaction.CommitAsync(ct);
        } catch (Exception error) when (committed) {
            throw PostCommitFailure(error);
        }
        return response;
    }

    public override async Task<RegistrationResponse?> ReadAsync(
        string?           clientId,
        string?           bearerToken,
        AdviceContext     context,
        CancellationToken ct
    ) {
        var authorized = await AuthorizeManagementAsync(clientId, bearerToken, ct);
        if (authorized is null) {
            return null;
        }

        var (application, token) = authorized.Value;

        // RFC 7592 §2.1: the read response is the complete current registration - metadata plus
        // the management URI and a usable registration access token.
        var response = await RegistrationMetadataMapper.ToResponse(application, securityMetadata, ct);
        if (await Advisor.For<IRegistrationResponseAdvisor<TApp>>()
                          .RunAsync(context, application, response, ct) != AdviseResult.Continue) {
            return null;
        }

        response.RegistrationClientUri = BuildRegistrationClientUri(options.Value, application.ClientId!);
        var reference = await CurrentOrRotatedRegistrationTokenAsync(application, token, ct);
        if (reference is null) {
            return null;
        }

        response.RegistrationAccessToken = reference;

        return response;
    }

    public override async Task<RegistrationResponse?> ReplaceAsync(
        string?           clientId,
        RegisterRequest   request,
        string?           bearerToken,
        AdviceContext     context,
        CancellationToken ct
    ) {
        var authorized = await AuthorizeManagementAsync(clientId, bearerToken, ct);
        if (authorized is null) {
            return null;
        }

        var (application, token) = authorized.Value;

        // RFC 7592 §3: the four server-managed fields must never appear in an update request.
        if (request.RegistrationAccessToken is not null
         || request.RegistrationClientUri is not null
         || request.ClientIdIssuedAt is not null
         || request.ClientSecretExpiresAt is not null) {
            throw new OAuthException(
                OAuthErrors.InvalidRequest,
                AuthorizationResources.REGISTRATION_FIELDS_SERVER_MANAGED);
        }

        // client_id is required on PUT and must name the client being replaced.
        if (string.IsNullOrWhiteSpace(request.ClientId)
         || !string.Equals(request.ClientId, clientId, StringComparison.Ordinal)) {
            throw new OAuthException(
                OAuthErrors.InvalidRequest,
                AuthorizationResources.REGISTRATION_CLIENT_ID_MISMATCH);
        }

        // A submitted client_secret must equal the stored one; clients cannot rotate it here.
        if (!string.IsNullOrWhiteSpace(request.ClientSecret)
         && !await VerifyCurrentClientSecretAsync(application, request.ClientSecret, ct)) {
            throw new OAuthException(
                OAuthErrors.InvalidClient,
                AuthorizationResources.REGISTRATION_CLIENT_SECRET_MISMATCH);
        }

        request = await PrepareRequestAsync(request, ct);
        PairwiseSubjectPolicy.ValidateRegistration(request.SubjectType, context.ServiceProvider, options.Value);
        var hadSecret = RequiresClientSecret(application);
        var nextMethod = string.IsNullOrWhiteSpace(request.TokenEndpointAuthMethod)
            ? ClientAuthMethods.ClientSecretBasic : request.TokenEndpointAuthMethod;
        if (hadSecret && nextMethod == ClientAuthMethods.ClientSecretJwt && application.TokenEndpointAuthMethod != nextMethod
         || application.TokenEndpointAuthMethod == ClientAuthMethods.ClientSecretJwt
            && nextMethod is ClientAuthMethods.ClientSecretBasic or ClientAuthMethods.ClientSecretPost) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }

        // Replace semantics: every writable field is overwritten; omitted fields fall back to
        // their profile default, never to the previously stored value.
        await RegistrationMetadataMapper.ApplyAsync(application, request, options, http, ct);

        await RunRequestAdvisorsAsync(context, request, application, ct);

        await ValidateResponseAlgorithmsAsync(application, ct);

        if (application.ClientId is not { Length: > 0 } clientIdValue || token.ReferenceId is not { Length: > 0 } currentReference) {
            return null;
        }

        var requiresSecret = RequiresClientSecret(application);
        var issueSecret = !hadSecret && requiresSecret && !await HasActiveClientSecretAsync(application, ct);
        var committed = false;
        RegistrationResponse? response = null;

        async Task StageAsync(IUnitOfWork transaction, string reference, CancellationToken cancellation) {
            await apps.UpdateAsync(application, transaction, cancellation);
            await securityMetadata.ReplaceAsync(application, request, transaction, cancellation);
            if (hadSecret && !requiresSecret) {
                await securityMetadata.RevokeClientSecretsAsync(application, transaction, cancellation);
            }
            var plainSecret = issueSecret
                ? await StageClientSecretAsync(application, clientIdValue, transaction, cancellation)
                : null;

            response = BuildWriteResponse(application, clientIdValue, request, plainSecret, reference);
            await RunWriteResponseAdvisorsAsync(context, application, response, cancellation);
            ObserveCommit(transaction, () => committed = true);
        }

        try {
            if (options.Value.RotateRegistrationTokens) {
                var reference = issuer.CreateReference();
                var successor = CreateRegistrationToken(application, reference);
                if (!await tokens.TryRotateAsync(token, [successor], ct, async (transaction, cancellation) => {
                        await StageAsync(transaction, reference, cancellation);
                        await apps.EnlistTokenPublicationAsync(transaction, [successor], cancellation);
                    })) {
                    if (committed) {
                        throw new InvalidOperationException("The rotation failed after publication.");
                    }
                    return null;
                }
            } else {
                await using var transaction = apps.BeginProvisioning();
                await StageAsync(transaction, currentReference, ct);
                await transaction.CommitAsync(ct);
            }
        } catch (Exception error) when (committed) {
            throw PostCommitFailure(error);
        }

        return response ?? throw new InvalidOperationException("The registration store did not stage the replacement.");
    }

    public override async Task<bool> DeleteAsync(
        string?           clientId,
        string?           bearerToken,
        AdviceContext     context,
        CancellationToken ct
    ) {
        var authorized = await AuthorizeManagementAsync(clientId, bearerToken, ct);
        if (authorized is null) {
            return false;
        }

        var (application, _) = authorized.Value;

        await apps.DeleteAsync(application, ct);
        return true;
    }

    #endregion

    /// <summary>
    ///     Prepares a registration access token row without persisting it: the initial POST
    ///     persists through <see cref="ITokenStore{TToken}.CreateAsync(TToken, IUnitOfWork, CancellationToken)" />,
    ///     while a rotation publishes through <see cref="ITokenStore{TToken}.TryRotateAsync" /> so
    ///     the successor is never observable without the predecessor's redemption.
    /// </summary>
    private TToken CreateRegistrationToken(TApp application, string reference) {
        var payload = JsonSerializer.Serialize(new RegistrationTokenPayload {
            ClientId  = application.ClientId,
            IssuedAt  = _time.GetUtcNow().ToUnixTimeSeconds(),
        });

        return new() {
            // Non-user artifact: Parent stays null so logout fan-outs keyed by subject never see it (spec §3.3).
            Parent       = null,
            Application  = application.CanonicalName,
            Type         = TokenTypes.Registration,
            Status       = TokenStatuses.Valid,
            Format       = TokenFormats.Reference,
            ReferenceId  = reference,
            Payload      = payload,
            // RFC 7592 §5: the token stays valid for as long as the client remains registered
            // unless the host configured a finite lifetime; a finite expiry is always enforced
            // and applies unchanged to every rotated successor.
            ExpireTime   = options.Value.RegistrationTokenLifetime is { } lifetime
                ? _time.GetUtcNow().UtcDateTime.Add(lifetime)
                : null,
        };
    }

    private static void ObserveCommit(IUnitOfWork transaction, Action onCommit) {
        transaction.AddCommitSink(CommitOrders.Domain, _ => {
            onCommit();
            return Task.CompletedTask;
        });
    }

    private static InvalidOperationException PostCommitFailure(Exception error) {
        return new("The client registration was committed, but a post-commit operation failed.", error);
    }

    private RegistrationResponse BuildWriteResponse(
        TApp application, string clientId, RegisterRequest request, string? plainSecret, string reference
    ) {
        var response = RegistrationMetadataMapper.ToResponse(application);
        if (request.Jwks is { ValueKind: JsonValueKind.Object } jwks) {
            response.Jwks = jwks.Clone();
        }
        if (!string.IsNullOrWhiteSpace(request.JwksUri)) {
            response.JwksUri = request.JwksUri;
        }
        response.ClientId = clientId;
        response.ClientSecret = plainSecret;
        response.ClientSecretExpiresAt = plainSecret is null ? null : 0;
        response.RegistrationAccessToken = reference;
        response.RegistrationClientUri = BuildRegistrationClientUri(options.Value, clientId);
        return response;
    }

    private static async Task RunWriteResponseAdvisorsAsync(
        AdviceContext context, TApp application, RegistrationResponse response, CancellationToken ct
    ) {
        if (await Advisor.For<IRegistrationResponseAdvisor<TApp>>()
                         .RunAsync(context, application, response, ct) != AdviseResult.Continue) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }
    }

    private static string BuildRegistrationClientUri(SchemataAuthorizationOptions options, string clientId) {
        return $"{CanonicalIssuer.Combine(options.Issuer, Endpoints.Register)}/{clientId}";
    }

    /// <summary>
    ///     Authenticates a management request: the bearer must be a valid, unexpired registration
    ///     token bound to exactly the named client, and that client must still exist.
    /// </summary>
    private async Task<(TApp Application, TToken Token)?> AuthorizeManagementAsync(string? clientId, string? bearerToken, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(bearerToken) || string.IsNullOrWhiteSpace(clientId)) {
            return null;
        }

        var token = await tokens.FindByReferenceIdAsync(bearerToken, ct);
        if (token?.Type != TokenTypes.Registration
            || token.Status != TokenStatuses.Valid
            || token.ExpireTime is { } expiry && expiry <= _time.GetUtcNow().UtcDateTime) {
            return null;
        }

        if (string.IsNullOrWhiteSpace(token.Payload)) {
            return null;
        }

        string bound;
        try {
            bound = JsonSerializer.Deserialize<RegistrationTokenPayload>(token.Payload)?.ClientId ?? string.Empty;
        } catch (JsonException) {
            return null;
        }

        if (!string.Equals(bound, clientId, StringComparison.Ordinal)) {
            return null;
        }

        var application = await apps.FindByClientIdAsync(clientId, ct);
        if (application is null) {
            return null;
        }

        return (application, token);
    }

    /// <summary>
    ///     Returns the registration token the management response carries: by default the current
    ///     reference (reference tokens are stored verbatim, so it stays usable), or a rotated one
    ///     when the host enabled rotation. The token store redeems the predecessor and publishes
    ///     the successor in one commit; a lost rotation returns <see langword="null" /> so the
    ///     loser never receives the now-redeemed predecessor, which the controller maps to 401.
    /// </summary>
    private async Task<string?> CurrentOrRotatedRegistrationTokenAsync(TApp application, TToken current, CancellationToken ct) {
        if (!options.Value.RotateRegistrationTokens) {
            return current.ReferenceId;
        }

        var successor = CreateRegistrationToken(application, issuer.CreateReference());
        return await tokens.TryRotateAsync(current, [successor], ct,
            (transaction, cancellation) => apps.EnlistTokenPublicationAsync(transaction, [successor], cancellation))
            ? successor.ReferenceId
            : null;
    }

    private async Task<bool> VerifyCurrentClientSecretAsync(TApp application, string secret, CancellationToken ct) {
        await foreach (var row in securities.ListByParentAsync(
                           SecurityParents.Application(application),
                           application.TokenEndpointAuthMethod == ClientAuthMethods.ClientSecretJwt
                               ? SecurityConstants.Kinds.Secret : SecurityConstants.Kinds.Password,
                           SecurityConstants.Usages.Authentication, SecurityConstants.Statuses.Valid, ct)) {
            return await verifier.VerifyAsync(row, secret, ct);
        }

        return false;
    }

    /// <summary>
    ///     Full software-statement validation and claim overlay shared by create and replace. A
    ///     statement that is not a well-formed JWT is malformed (<c>invalid_software_statement</c>);
    ///     a well-formed one is rejected unless the host trusts its issuer
    ///     (<c>unapproved_software_statement</c>). Statement claims whose shapes do not match the
    ///     metadata fields surface as <c>invalid_client_metadata</c>, never as uncaught
    ///     deserialization failures crossing the endpoint.
    /// </summary>
    private async Task<RegisterRequest> PrepareRequestAsync(RegisterRequest request, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(request.SoftwareStatement)) {
            return request;
        }

        try {
            _ = new JsonWebToken(request.SoftwareStatement);
        } catch (Exception ex) when (ex is ArgumentException or SecurityTokenMalformedException) {
            throw new OAuthException(OAuthErrors.InvalidSoftwareStatement,
                AuthorizationResources.SOFTWARE_STATEMENT_NOT_WELL_FORMED);
        }

        var validation = softwareStatements is null
            ? SoftwareStatementValidationResult.Unapproved
            : await softwareStatements.ValidateAndExtractAsync(request.SoftwareStatement, ct);
        if (!validation.IsValid) {
            throw new OAuthException(OAuthErrors.InvalidSoftwareStatement,
                AuthorizationResources.SOFTWARE_STATEMENT_NOT_WELL_FORMED);
        }
        if (validation.Claims is not { } claims) {
            throw new OAuthException(OAuthErrors.UnapprovedSoftwareStatement,
                AuthorizationResources.SOFTWARE_STATEMENT_ISSUER_NOT_APPROVED);
        }

        // RFC 7591 §2.3: metadata asserted by a validated statement takes precedence over the
        // same-named plain request values; untrusted body values never override it.
        try {
            return ApplySoftwareStatement(request, claims);
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or NotSupportedException) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }
    }

    /// <summary>
    ///     Runs the registration request advisors once; a non-Continue verdict rejects the
    ///     registration with <c>invalid_client_metadata</c> on both the create and replace paths.
    /// </summary>
    private static async Task RunRequestAdvisorsAsync(
        AdviceContext   ctx,
        RegisterRequest request,
        TApp            application,
        CancellationToken ct
    ) {
        if (await Advisor.For<IRegistrationRequestAdvisor<TApp>>()
                         .RunAsync(ctx, request, application, ct) != AdviseResult.Continue) {
            throw new OAuthException(
                OAuthErrors.InvalidClientMetadata,
                AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }
    }

    private RegisterRequest ApplySoftwareStatement(
        RegisterRequest                  request,
        IDictionary<string, JsonElement> claims
    ) {
        var serverManaged = new HashSet<string>(StringComparer.Ordinal) {
            "client_id", "client_secret", "client_secret_expires_at", "client_id_issued_at",
            "registration_access_token", "registration_client_uri", "software_statement",
        };

        var serializerOptions = json.Value;
        var root = JsonSerializer.SerializeToNode(request, serializerOptions)?.AsObject() ?? new JsonObject();
        foreach (var (key, value) in claims) {
            if (!serverManaged.Contains(key)) {
                root[key] = JsonSerializer.SerializeToNode(value, serializerOptions);
            }
        }

        return root.Deserialize<RegisterRequest>(serializerOptions)
            ?? throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
    }

    private static bool RequiresClientSecret(SchemataApplication application) {
        return application.TokenEndpointAuthMethod == ClientAuthMethods.ClientSecretJwt
            || application.TokenEndpointAuthMethod is ClientAuthMethods.ClientSecretBasic or ClientAuthMethods.ClientSecretPost
                && application.IsConfidential;
    }

    private async Task<string> StageClientSecretAsync(
        TApp              application,
        string            clientId,
        IUnitOfWork       transaction,
        CancellationToken ct
    ) {
        var symmetric = application.TokenEndpointAuthMethod == ClientAuthMethods.ClientSecretJwt;
        var secret    = RegistrationMetadataMapper.Base64UrlEncode(RandomNumberGenerator.GetBytes(symmetric ? 64 : 32));
        var row = new TSecurity {
            Parent    = SecurityParents.Application(application),
            Key       = clientId,
            Kind      = symmetric ? SecurityConstants.Kinds.Secret : SecurityConstants.Kinds.Password,
            Usage     = SecurityConstants.Usages.Authentication,
            Algorithm = symmetric ? application.TokenEndpointAuthSigningAlg ?? SigningAlgorithms.HmacSha256 : SecurityConstants.Algorithms.Pbkdf2,
            Status    = SecurityConstants.Statuses.Valid,
        };
        row.Value = symmetric ? secret : await verifier.HashAsync(row, secret, ct);
        await securities.CreateAsync(row, transaction, ct);
        return secret;
    }

    private async Task<bool> HasActiveClientSecretAsync(TApp application, CancellationToken ct) {
        var kind = application.TokenEndpointAuthMethod == ClientAuthMethods.ClientSecretJwt
            ? SecurityConstants.Kinds.Secret
            : SecurityConstants.Kinds.Password;
        await foreach (var _ in securities.ListByParentAsync(
                           SecurityParents.Application(application),
                           kind,
                           SecurityConstants.Usages.Authentication,
                           SecurityConstants.Statuses.Valid,
                           ct)) {
            return true;
        }

        return false;
    }

    /// <summary>Checks current signing capability for the client's protected responses.</summary>
    private async Task ValidateResponseAlgorithmsAsync(TApp application, CancellationToken ct) {
        var idAlgorithm = SchemataApplicationMetadata.HasScope(application, Scopes.OpenId)
            ? TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(application.IdTokenSignedResponseAlg) : null;
        var userInfoAlgorithm = application.UserinfoSignedResponseAlg;
        var needsId = !string.IsNullOrWhiteSpace(idAlgorithm);
        var needsUserInfo = !string.IsNullOrWhiteSpace(userInfoAlgorithm);
        if (!needsId && !needsUserInfo) return;
        if (idAlgorithm == "none" || userInfoAlgorithm == "none") {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }
        await foreach (var row in securities.ListByParentAsync(
                           SecurityParents.Issuer(options.Value.Issuer!), null, SecurityConstants.Usages.Signing,
                           SecurityConstants.Statuses.Valid, ct)) {
            var algorithm = SecurityKeyAdapter.ToSigningAlgorithm(row.Algorithm);
            if (algorithm == idAlgorithm) needsId = false;
            if (algorithm == userInfoAlgorithm) needsUserInfo = false;
        }
        if (needsId || needsUserInfo) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }
    }
}
