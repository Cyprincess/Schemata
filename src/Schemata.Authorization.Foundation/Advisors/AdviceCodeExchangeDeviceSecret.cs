using System;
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
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

public sealed class AdviceCodeExchangeDeviceSecret<TApp, TToken> : ICodeExchangeAdvisor<TApp>
    where TApp : SchemataApplication
    where TToken : SchemataToken, new()
{
    private readonly IApplicationManager<TApp> _apps;
    private readonly ITokenStore<TToken> _tokens;
    private readonly IDeviceIdResolver _devices;
    private readonly NativeSingleSignOnOptions _options;
    private readonly TimeProvider _time;

    public AdviceCodeExchangeDeviceSecret(
        IApplicationManager<TApp>              apps,
        ITokenStore<TToken>             tokens,
        IDeviceIdResolver                      devices,
        IOptions<NativeSingleSignOnOptions> options,
        TimeProvider?                          time = null
    ) {
        _apps    = apps;
        _tokens  = tokens;
        _devices = devices;
        _options = options.Value;
        _time    = time ?? TimeProvider.System;
    }

    public int Order => 900_000_000 - 20_000_000;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext             ctx,
        CodeExchangeContext<TApp> exchange,
        CancellationToken         ct = default
    ) {
        var request = exchange.Request;
        var client  = exchange.Application;
        if (request is null || client is null) {
            return AdviseResult.Continue;
        }

        var grant = exchange.Grant;
        if (grant?.Profile == GrantProfiles.OAuth && !string.IsNullOrWhiteSpace(request.DeviceSecret)) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED);
        }

        var scope = grant?.Scope ?? request.Scope ?? exchange.Payload?.Scope;
        if (string.IsNullOrWhiteSpace(scope) || !ScopeParser.Contains(scope, Scopes.DeviceSso)) {
            return AdviseResult.Continue;
        }

        if (!ScopeParser.Contains(scope, Scopes.OpenId)
            || !await _apps.HasScopeAsync(client, Scopes.DeviceSso, ct)) {
            throw new OAuthException(OAuthErrors.InvalidScope, AuthorizationResources.INVALID_SCOPE);
        }

        var sid    = exchange.CodeToken?.SessionId;
        if (string.IsNullOrWhiteSpace(sid)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }
        var source = SecurityParents.Application(client);
        var device = await _devices.ResolveAsync(null, exchange.CodeToken?.Parent, ct);

        if (grant?.Profile != GrantProfiles.OpenIdConnect) {
            throw new OAuthException(OAuthErrors.InvalidScope, AuthorizationResources.INVALID_SCOPE);
        }

        // An offline code carries no online authority to fall back on after scope narrowing.
        if (grant.NativeSessionKind == NativeSessionKinds.Offline && !grant.FamilyEstablished
            && !ScopeParser.Contains(scope, Scopes.OfflineAccess)) {
            throw new OAuthException(OAuthErrors.InvalidGrant, AuthorizationResources.INVALID_GRANT);
        }

        // §3.4: invalid supplied secret is treated as absent. If a valid one is supplied, reuse it.
        if (!string.IsNullOrWhiteSpace(request.DeviceSecret)) {
            var existing = await _tokens.FindByReferenceIdAsync(request.DeviceSecret, ct);
            if (existing?.ReferenceId is { } existingReference) {
                var proposedFamily = grant.Family;
                grant.Family = existing.Family;
                if (DeviceSecretBinding.IsUsable(existing, client, sid, device, grant, _time.GetUtcNow().UtcDateTime)
                    && grant.Family is { } family && await _tokens.IsFamilyActiveAsync(family, ct)) {
                    grant.FamilyEstablished = true;
                    exchange.DeviceSecret = new DeviceSecretIssuance(
                        existingReference, existing.DeviceId, existing.Application, existing.SessionId,
                        existing.Family);
                    return AdviseResult.Continue;
                }
                grant.Family = proposedFamily;
                grant.FamilyEstablished = false;
            }
        }

        grant.Family ??= Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        var (prepared, reference) = Prepare(source, device, sid, grant);
        exchange.DeviceSecret = new DeviceSecretIssuance(
            reference, device, source, sid, grant.Family, prepared);
        return AdviseResult.Continue;
    }

    private (TToken Token, string Reference) Prepare(
        string? sourceClientId, string? deviceId, string? sessionId, AuthorizationGrantContext grant) {
        var reference = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var now       = _time.GetUtcNow().UtcDateTime;
        var payload   = JsonSerializer.Serialize(new {
            client = sourceClientId,
            device = deviceId,
            sid    = sessionId,
            ts     = now,
        });
        TToken token = new() {
            Type        = TokenTypes.DeviceSecret,
            Status      = TokenStatuses.Valid,
            Format      = TokenFormats.Reference,
            ReferenceId = reference,
            Payload     = payload,
            Application = sourceClientId,
            SessionId   = sessionId,
            DeviceId    = deviceId,
            Family      = grant.Family,
            GrantContext = AuthorizationGrantContexts.Serialize(grant),
            ExpireTime  = now + _options.DeviceSecretLifetime,
        };
        return (token, reference);
    }
}