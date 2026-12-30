using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     OIDC UserInfo endpoint per
///     <seealso href="https://openid.net/specs/openid-connect-core-1_0.html#UserInfo">
///         OpenID Connect Core 1.0 §5.3:
///         UserInfo Endpoint
///     </seealso>
///     .
///     Returns claims about the authenticated end-user.  Runs the
///     <see cref="IUserInfoAdvisor" /> pipeline to fill the user-info context,
///     then the <see cref="IClaimsAdvisor" /> pipeline to resolve claims,
///     and finally filters claims by <see cref="IDestinationAdvisor" /> to
///     only include those allowed for the <c>userinfo</c> destination.
/// </summary>
public sealed class UserInfoHandler(IUserInfoResponseProtector? protector) : UserInfoEndpoint
{
    public override async Task<AuthorizationResult> HandleAsync(
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct
    ) {
        var sub    = principal.FindFirstValue(IdentityClaims.Subject);
        var scope  = principal.FindFirstValue(Claims.Scope);
        var client = principal.FindFirstValue(Claims.ClientId);
        var scopes = ScopeParser.Parse(scope);

        var info = new UserInfoContext {
            Principal       = principal,
            InternalSubject = sub,
            GrantedScopes   = scopes,
            IsEndUserToken  = string.Equals(
                principal.FindFirstValue(Claims.GrantSubjectKind), GrantSubjectKinds.EndUser,
                StringComparison.Ordinal),
        };

        switch (await Advisor.For<IUserInfoAdvisor>()
                             .RunAsync(context, info, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when info.Result is { } result:
                return result;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.AccessDenied, AuthorizationResources.ACCESS_DENIED);
        }

        var claims = new List<Claim>();

        if (!string.IsNullOrWhiteSpace(sub)) {
            claims.Add(new(IdentityClaims.Subject, sub));
        }

        if (!string.IsNullOrWhiteSpace(client)) {
            claims.Add(new(Claims.ClientId, client));
        }
        var issuance = new AuthorizationClaimContext { IssuedSubject = principal.FindFirstValue(Claims.IssuedSubject) };

        switch (await Advisor.For<IClaimsAdvisor>()
                             .RunAsync(context, claims, issuance, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when issuance.Result is { } result:
                return result;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.AccessDenied, AuthorizationResources.ACCESS_DENIED);
        }

        
        foreach (var claim in claims) {
            var destinations = new HashSet<string>();

            switch (await Advisor.For<IDestinationAdvisor>()
                                 .RunAsync(context, claim, destinations, principal, issuance, ct)) {
                case AdviseResult.Continue:
                case AdviseResult.Handle:
                    break;
                case AdviseResult.Block:
                default:
                    continue;
            }

            if (destinations.Count == 0) {
                continue;
            }

            foreach (var d in destinations) {
                claim.Properties[d] = Parameters.Token;
            }
        }

        var list = claims.Where(c => c.Properties.ContainsKey(ClaimDestinations.UserInfo)).ToList();

        var dict = list.GroupBy(c => c.Type)
                       .ToDictionary(
                            g => g.Key,
                            g => g.Key == IdentityClaims.Subject && issuance.IssuedSubject is { } issued
                                ? issued
                                : g.Count() == 1 ? ReadValue(g.First()) : g.Select(ReadValue).ToArray());

        // Core 1.0 §5.3.2: a client that registered userinfo_signed_response_alg (and/or the
        // encryption parameters) receives the claim set as a JWT instead of plain JSON.
        var jwt = protector is null ? null : await protector.ProtectAsync(client, dict, ct);

        return AuthorizationResult.Content(jwt is null ? dict : jwt);
    }

    private static object ReadValue(Claim claim) => claim.ValueType switch {
        "JSON" or "JSON_ARRAY" => JsonSerializer.Deserialize<JsonElement>(claim.Value),
        ClaimValueTypes.Boolean => bool.Parse(claim.Value),
        ClaimValueTypes.Integer or ClaimValueTypes.Integer32 or ClaimValueTypes.Integer64 =>
            long.Parse(claim.Value, CultureInfo.InvariantCulture),
        ClaimValueTypes.UInteger32 or ClaimValueTypes.UInteger64 =>
            ulong.Parse(claim.Value, CultureInfo.InvariantCulture),
        ClaimValueTypes.Double => double.Parse(claim.Value, CultureInfo.InvariantCulture),
        _ => claim.Value,
    };
}
