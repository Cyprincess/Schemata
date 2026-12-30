using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Extensions;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Handles device-code consent/login interaction for the OAuth 2.0 Device
///     Authorization flow per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc8628.html">RFC 8628: OAuth 2.0 Device Authorization Grant</seealso>
///     .
///     For device verification, use <c>GET</c> to retrieve consent details,
///     <c>POST</c> to approve, and <c>DELETE</c> to deny.
///     Implements <see cref="IInteractionHandler" /> for <see cref="TokenTypeUris.UserCode" />.
/// </summary>
public sealed class DeviceInteractionHandler<TApp, TAuth, TScope, TToken>(
    IApplicationManager<TApp>              apps,
    ITokenStore<TToken>                    tokens,
    IScopeManager<TScope>                  scopes,
    IAuthorizationManager<TAuth>           auths,
    IOptions<SchemataAuthorizationOptions> options,
    IOptions<JsonSerializerOptions>        json,
    TimeProvider?                          time = null,
    IAuthenticationContextProvider?        contexts = null
) : IInteractionHandler
    where TApp : SchemataApplication
    where TAuth : SchemataAuthorization, new()
    where TScope : SchemataScope
    where TToken : SchemataToken, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IInteractionHandler Members

    public string CodeType => TokenTypeUris.UserCode;

    /// <summary>
    ///     Returns the device consent details: the client application metadata
    ///     and requested scopes resolved from the device code payload.
    /// </summary>
    /// <param name="request">Interaction request containing the user code.</param>
    /// <param name="issuer">Token issuer URI.</param>
    /// <param name="ct">A cancellation token.</param>
    public async Task<AuthorizationResult> GetDetailsAsync(
        InteractRequest   request,
        string            issuer,
        CancellationToken ct
    ) {
        var token = await tokens.FindByReferenceIdAsync(request.UserCode, ct);
        if (token?.Status != TokenStatuses.Valid
         || token.Type != TokenTypes.UserCode
            || (token.ExpireTime.HasValue && token.ExpireTime.Value <= _time.GetUtcNow().UtcDateTime)
         || string.IsNullOrWhiteSpace(token.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var clear = token.Payload;

        var uc = JsonSerializer.Deserialize<UserCodePayload>(clear, json.Value);
        if (string.IsNullOrWhiteSpace(uc?.DeviceCodeName)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var device = await tokens.FindByNameAsync(uc.DeviceCodeName, ct);
        if (device?.Status != TokenStatuses.Valid
         || device.Type != TokenTypes.DeviceCode
            || (device.ExpireTime.HasValue && device.ExpireTime.Value <= _time.GetUtcNow().UtcDateTime)
         || string.IsNullOrWhiteSpace(device.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var deviceClear = device.Payload;

        var payload = JsonSerializer.Deserialize<DeviceCodePayload>(deviceClear, json.Value);
        if (string.IsNullOrWhiteSpace(payload?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var application = await apps.FindByClientIdAsync(payload.ClientId, ct);
        if (string.IsNullOrWhiteSpace(application?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var requested = ScopeParser.Parse(payload.Scope);

        var list = await scopes.ResolveScopesAsync(requested, ct)
                               .Map(s => {
                                    var scope = new ScopeResponse { Name = s.Name };
                                    s.CopyLabels(scope);
                                    return scope;
                                }, ct).ToListAsync(ct);

        var client = new ApplicationResponse { ClientId = payload.ClientId };
        application.CopyLabels(client);

        return AuthorizationResult.Content(new InteractionResponse {
            Type        = InteractionTypes.Device,
            Application = client,
            Scopes      = list,
        });
    }

    /// <summary>
    ///     Approves the device authorization request: updates the device code
    ///     status to <see cref="TokenStatuses.Authorized" />, attaches the subject
    ///     and authorization reference, then revokes the user code.
    ///     Returns HTTP 204 via <see cref="NoContentException" />.
    /// </summary>
    /// <param name="request">Interaction request containing the user code.</param>
    /// <param name="principal">The authenticated resource owner.</param>
    /// <param name="issuer">Token issuer URI.</param>
    /// <param name="parent">The current request execution context.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="browser">The interaction’s browser session context; device approval does not write the browser mirror.</param>
    public async Task<AuthorizationResult> ApproveAsync(
        InteractRequest   request,
        ClaimsPrincipal   principal,
        string            issuer,
        AdviceContext     parent,
        CancellationToken ct,
        IBrowserSessionContext? browser = null
    ) {
        var subject = principal.FindFirstValue(IdentityClaims.Subject);
        if (string.IsNullOrWhiteSpace(subject)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.USER_IDENTITY_REQUIRED);
        }

        var token = await tokens.FindByReferenceIdAsync(request.UserCode, ct);
        if (token?.Status != TokenStatuses.Valid
         || token.Type != TokenTypes.UserCode
            || (token.ExpireTime.HasValue && token.ExpireTime.Value <= _time.GetUtcNow().UtcDateTime)
         || string.IsNullOrWhiteSpace(token.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var clear = token.Payload;

        var uc = JsonSerializer.Deserialize<UserCodePayload>(clear, json.Value);
        if (string.IsNullOrWhiteSpace(uc?.DeviceCodeName)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var device = await tokens.FindByNameAsync(uc.DeviceCodeName, ct);
        if (device?.Status != TokenStatuses.Valid
         || device.Type != TokenTypes.DeviceCode
            || (device.ExpireTime.HasValue && device.ExpireTime.Value <= _time.GetUtcNow().UtcDateTime)
         || string.IsNullOrWhiteSpace(device.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var deviceClear = device.Payload;

        var payload = JsonSerializer.Deserialize<DeviceCodePayload>(deviceClear, json.Value);
        if (string.IsNullOrWhiteSpace(payload?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var application = await apps.FindByClientIdAsync(payload.ClientId, ct);
        if (string.IsNullOrWhiteSpace(application?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var authorization = new TAuth {
            Application = application.CanonicalName,
            Subject     = subject,
            Type        = AuthorizationTypes.Device,
            Status      = TokenStatuses.Valid,
            Scopes      = payload.Scope,
        };
        await auths.CreateAsync(authorization, ct);

        var sid = principal.FindFirstValue(options.Value.SessionIdClaimType);
        var authentication = contexts is null
            ? AuthenticationContextExtensions.Read(principal.Claims)
            : await contexts.GetContextAsync(principal, ct);
        var grant = AuthorizationGrantContexts.Create(
            subject, payload.Scope, sid, GrantTypes.DeviceCode, authentication, GrantProfiles.OAuth);

        device.Parent        = subject;
        device.Status        = TokenStatuses.Authorized;
        device.Authorization = authorization.CanonicalName;
        device.SessionId     = sid;
        device.GrantContext  = AuthorizationGrantContexts.Serialize(grant);

        await tokens.UpdateAsync(device, ct,
            (transaction, cancellation) => apps.EnlistTokenPublicationAsync(transaction, [device], cancellation));
        await tokens.RevokeAsync(token, ct);

        throw new NoContentException();
    }

    /// <summary>
    ///     Denies the device authorization request: sets the device code status
    ///     to <see cref="TokenStatuses.Denied" /> and revokes the user code.
    /// </summary>
    /// <inheritdoc />
    public async Task DenyAsync(InteractRequest request, AdviceContext parent, CancellationToken ct, string? browserState = null) {
        var token = await tokens.FindByReferenceIdAsync(request.UserCode, ct);
        if (token?.Type != TokenTypes.UserCode || string.IsNullOrWhiteSpace(token.Payload)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var clear = token.Payload;

        var uc = JsonSerializer.Deserialize<UserCodePayload>(clear, json.Value);
        if (string.IsNullOrWhiteSpace(uc?.DeviceCodeName)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        var device = await tokens.FindByNameAsync(uc.DeviceCodeName, ct);
        if (device?.Type != TokenTypes.DeviceCode) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        device.Status = TokenStatuses.Denied;

        await tokens.UpdateAsync(device, ct);
        await tokens.RevokeAsync(token, ct);
    }

    #endregion
}
