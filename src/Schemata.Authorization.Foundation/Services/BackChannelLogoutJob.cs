using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Security.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     OIDC Back-Channel Logout HTTP POST per
///     <seealso href="https://openid.net/specs/openid-connect-backchannel-1_0.html">OpenID Connect Back-Channel Logout 1.0</seealso>.
///     Signs the logout token at execution time from the recipient facts persisted as job
///     variables, then POSTs it form-urlencoded to the relying party. Requires the
///     <c>uri</c>, <c>audience</c>, and either <c>subject</c> or <c>sid</c> variables —
///     §2.4 mandates that the logout token carry <c>sub</c> or <c>sid</c>. Missing facts,
///     signing failure, a non-success response, or a non-cancellation transport failure becomes
///     a failed execution. Cancellation, including HTTP timeout, leaves it for re-dispatch.
/// </summary>
[ScheduledJob(JobKey)]
public sealed class BackChannelLogoutJob<TSecurity>(
    IHttpClientFactory                     factory,
    TokenService<TSecurity>                issuer,
    IOptions<SchemataAuthorizationOptions> options,
    TimeProvider?                          time = null
) : IScheduledJob
    where TSecurity : SchemataSecurity, new()
{
    /// <summary>Stable scheduler key persisted on back-channel logout execution rows.</summary>
    public const string JobKey = "schemata.authorization.logout.backchannel";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        var uri      = Require(context, BackChannelLogoutService.VariableKeys.Uri);
        var audience = Require(context, BackChannelLogoutService.VariableKeys.Audience);
        context.Variables.TryGetValue(BackChannelLogoutService.VariableKeys.Subject, out var subject);
        context.Variables.TryGetValue(BackChannelLogoutService.VariableKeys.SessionId, out var session);
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(session)) {
            // OIDC Back-Channel Logout §2.4 — the logout token MUST carry either sub or sid.
            throw new InvalidOperationException(
                "Back-channel logout job requires the 'subject' or 'sid' variable.");
        }
        context.Variables.TryGetValue(BackChannelLogoutService.VariableKeys.SigningAlgorithm, out var algorithm);

        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString("n")),
            new(Claims.Events, "{\"" + EventTypes.LogoutEvent + "\":{}}", JsonClaimValueTypes.Json),
            new(Claims.Audience, audience),
        };
        if (!string.IsNullOrWhiteSpace(options.Value.Issuer)) claims.Add(new(Claims.Issuer, options.Value.Issuer));
        if (!string.IsNullOrWhiteSpace(subject)) claims.Add(new(IdentityClaims.Subject, subject));
        if (!string.IsNullOrWhiteSpace(session)) claims.Add(new(Claims.SessionId, session));

        var issuedAt = _time.GetUtcNow();
        await using var signing = await issuer.BeginSigningAsync(TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(algorithm), ct);
        var jwt = issuer.CreateToken(
            signing, signing.Signing, claims, issuedAt, issuedAt + BackChannelLogoutService.LogoutTokenLifetime,
            typ: TokenMediaTypes.Logout);

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target)
         || string.IsNullOrEmpty(target.Host)
         || (target.Scheme != Uri.UriSchemeHttps
          && !((options.Value.AllowHttpUris || options.Value.AllowHttpLogoutUris) && target.Scheme == Uri.UriSchemeHttp))) {
            throw new InvalidOperationException($"Back-channel logout URI '{uri}' is not allowed.");
        }

        var client = factory.CreateClient(nameof(BackChannelLogoutService));
        using var content  = new FormUrlEncodedContent([new(Parameters.LogoutToken, jwt)]);
        using var request  = new HttpRequestMessage(HttpMethod.Post, target) { Content = content };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        if (context.Execution is { } execution) {
            execution.Output = uri;
        }
    }

    #endregion

    private static string Require(JobContext context, string key) {
        if (!context.Variables.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) {
            throw new InvalidOperationException($"Back-channel logout job requires the '{key}' variable.");
        }

        return value;
    }
}
