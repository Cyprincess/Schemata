using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Extensions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Authentication;

/// <summary>Uses the persisted token row to establish revocation status and internal identity.</summary>
public sealed class StatefulAccessTokenValidator<TApp, TSecurity, TToken>(
    TokenService<TSecurity> issuer,
    ITokenStore<TToken> tokens,
    IOptions<SchemataAuthorizationOptions> options
) : IAccessTokenValidator<TApp, TSecurity, TToken>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    public async Task<ValidatedAccessToken?> ValidateAsync(string token, string scheme, CancellationToken ct = default) {
        var entity = await tokens.FindByReferenceIdAsync(token, ct);
        var nonceScope = entity?.Application;
        if (string.IsNullOrWhiteSpace(nonceScope)
         || entity?.Type != TokenTypes.AccessToken || entity.Status != TokenStatuses.Valid) {
            return null;
        }

        var principal = entity.Format switch {
            TokenFormats.Reference when !string.IsNullOrWhiteSpace(entity.Payload) => await issuer.Validate(entity.Payload),
            TokenFormats.Jwt or TokenFormats.Jwe => await issuer.ValidateAccessToken(token),
            _ => null,
        };
        if (principal?.Identity is not ClaimsIdentity identity
         || principal.MatchAccessTokenAudience(options.Value) is not { } resource) return null;

        var claims = identity.Claims.Where(c => c.Type is not (IdentityClaims.Subject or Claims.GrantSubjectKind
                                or Claims.GrantProfile or Claims.PairwiseSubject or Claims.IssuedSubject))
                             .Append(new(IdentityClaims.Subject, entity.Parent ?? string.Empty)).ToList();
        if (identity.FindFirst(IdentityClaims.Subject) is { Value.Length: > 0 } issued) {
            claims.Add(new(Claims.IssuedSubject, issued.Value));
        }
        var grant = AuthorizationGrantContexts.Deserialize(entity.GrantContext);
        if (!string.IsNullOrWhiteSpace(grant?.SubjectKind)) claims.Add(new(Claims.GrantSubjectKind, grant.SubjectKind));
        if (!string.IsNullOrWhiteSpace(grant?.Profile)) claims.Add(new(Claims.GrantProfile, grant.Profile));
        var authenticated = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme, IdentityClaims.Subject, IdentityClaims.Role));
        return new(authenticated, resource, nonceScope, principal.ReadDpopThumbprint());
    }
}
