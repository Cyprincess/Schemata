using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Extensions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Authentication;

/// <summary>Validates signed access JWTs without reading token rows. Token revocation takes effect at expiry.</summary>
public sealed class StatelessJwtAccessTokenValidator<TApp, TSecurity, TToken>(
    TokenService<TSecurity> issuer,
    IApplicationManager<TApp> applications,
    IOptions<SchemataAuthorizationOptions> options,
    IPairwiseSubjectTranslator? subjects = null
) : IAccessTokenValidator<TApp, TSecurity, TToken>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken
{
    public async Task<ValidatedAccessToken?> ValidateAsync(string token, string scheme, CancellationToken ct = default) {
        var verified = await issuer.ValidateSignedAccessTokenAsync(token, ct);
        if (verified.Principal is not { Identity: ClaimsIdentity identity } principal
         || verified.Subject is not { } issuedSubject || verified.ClientId is not { } client
         || scheme == Schemes.Dpop && verified.Thumbprint is null
         || principal.MatchAccessTokenAudience(options.Value) is not { } resource) {
            return null;
        }

        var application = await applications.FindByClientIdAsync(client, ct);
        if (application?.CanonicalName is not { Length: > 0 } nonceScope) return null;

        var subject = issuedSubject;
        if (subjects is not null) {
            var canonical = await subjects.ToCanonicalAsync(subject, principal, ct);
            if (string.IsNullOrWhiteSpace(canonical)
             || principal.HasClaim(Claims.PairwiseSubject, "true") && canonical == subject) {
                return null;
            }
            subject = canonical;
        } else if (principal.HasClaim(Claims.PairwiseSubject, "true")) {
            return null;
        }

        var claims = identity.Claims.Where(c => c.Type is not (IdentityClaims.Subject or Claims.PairwiseSubject or Claims.IssuedSubject))
                             .Append(new(IdentityClaims.Subject, subject))
                             .Append(new(Claims.IssuedSubject, issuedSubject));
        return new(new(new ClaimsIdentity(claims, scheme, IdentityClaims.Subject, IdentityClaims.Role)),
            resource, nonceScope, verified.Thumbprint);
    }
}
