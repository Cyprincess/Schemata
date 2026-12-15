using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

internal sealed class StatelessAccessJwtClaimsProjector : IAccessJwtClaimsProjector
{
    public void Project(List<Claim> claims, string? canonicalSubject, AuthorizationGrantContext? grant) {
        claims.RemoveAll(claim => claim.Type is Claims.GrantSubjectKind or Claims.GrantProfile or Claims.PairwiseSubject);
        if (!string.IsNullOrWhiteSpace(grant?.SubjectKind)) claims.Add(new(Claims.GrantSubjectKind, grant.SubjectKind));
        if (!string.IsNullOrWhiteSpace(grant?.Profile)) claims.Add(new(Claims.GrantProfile, grant.Profile));
        if (claims.FirstOrDefault(claim => claim.Type == IdentityClaims.Subject) is { } wire && wire.Value != canonicalSubject) {
            claims.Add(new(Claims.PairwiseSubject, "true", ClaimValueTypes.Boolean));
        }
    }
}
