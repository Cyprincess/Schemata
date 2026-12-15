using System.Collections.Generic;
using System.Security.Claims;

namespace Schemata.Authorization.Skeleton.Services;

/// <summary>Projects trusted grant metadata into signed JWT access tokens at issuance.</summary>
public interface IAccessJwtClaimsProjector
{
    /// <summary>Enriches the wire claims without exposing the canonical value of a projected subject.</summary>
    void Project(List<Claim> claims, string? canonicalSubject, AuthorizationGrantContext? grant);
}
