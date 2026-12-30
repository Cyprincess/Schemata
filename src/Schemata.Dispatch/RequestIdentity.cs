using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;

namespace Schemata.Dispatch;

/// <summary>Allowlisted snapshot of one <see cref="Claim" /> carried inside a protected internal request envelope.</summary>
public sealed record RequestClaim(
    string                               Type,
    string                               Value,
    string                               ValueType,
    string                               Issuer,
    string                               OriginalIssuer,
    IReadOnlyDictionary<string, string>? Properties = null
);

/// <summary>Allowlisted snapshot of one <see cref="ClaimsIdentity" /> without bootstrap contexts or raw cookies.</summary>
public sealed record RequestClaimsIdentity(
    string?                     AuthenticationType,
    string                      NameType,
    string                      RoleType,
    IReadOnlyList<RequestClaim> Claims
);

/// <summary>
///     Allowlisted snapshot of a <see cref="ClaimsPrincipal" /> distinguishing absent callers (<see langword="null" />),
///     anonymous principals, and multi-identity authenticated principals across mutually trusted application hosts.
/// </summary>
public sealed record RequestIdentity(IReadOnlyList<RequestClaimsIdentity> Identities)
{
    /// <summary>
    ///     Captures an allowlisted snapshot of <paramref name="principal" />.
    ///     Returns <see langword="null" /> only when <paramref name="principal" /> is <see langword="null" />.
    ///     Rejects policies that would silently downgrade an authenticated principal.
    /// </summary>
    public static RequestIdentity? Capture(
        ClaimsPrincipal?              principal,
        Func<ClaimsIdentity, bool>?   allowIdentity = null,
        Func<Claim, bool>?            allowClaim    = null,
        Func<string, bool>?           allowProperty = null
    ) {
        if (principal is null) {
            return null;
        }

        var wasAuthenticated = false;
        var identities       = new List<RequestClaimsIdentity>();

        foreach (var identity in principal.Identities) {
            if (identity.IsAuthenticated) {
                wasAuthenticated = true;
            }

            if (allowIdentity is not null && !allowIdentity(identity)) {
                throw new InvalidOperationException("Caller identity is not permitted for request delegation.");
            }

            var authType = string.IsNullOrEmpty(identity.AuthenticationType) ? null : identity.AuthenticationType;
            if (authType is not null && string.IsNullOrWhiteSpace(authType)) {
                throw new InvalidOperationException("Caller authentication type is invalid.");
            }

            var nameType = string.IsNullOrEmpty(identity.NameClaimType) ? ClaimsIdentity.DefaultNameClaimType : identity.NameClaimType;
            var roleType = string.IsNullOrEmpty(identity.RoleClaimType) ? ClaimsIdentity.DefaultRoleClaimType : identity.RoleClaimType;

            var claims = new List<RequestClaim>();
            foreach (var claim in identity.Claims) {
                if (allowClaim is not null && !allowClaim(claim)) {
                    continue;
                }

                Dictionary<string, string>? properties = null;
                if (claim.Properties.Count > 0) {
                    foreach (var pair in claim.Properties) {
                        if (string.IsNullOrEmpty(pair.Key) || pair.Value is null) {
                            continue;
                        }

                        if (allowProperty is not null && !allowProperty(pair.Key)) {
                            continue;
                        }

                        properties ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        properties[pair.Key] = pair.Value;
                    }
                }

                claims.Add(new RequestClaim(
                    claim.Type,
                    claim.Value,
                    claim.ValueType,
                    claim.Issuer,
                    claim.OriginalIssuer,
                    properties));
            }

            identities.Add(new RequestClaimsIdentity(authType, nameType, roleType, claims));
        }

        var hasAuthenticated = false;
        for (var i = 0; i < identities.Count; i++) {
            if (identities[i].AuthenticationType is not null) {
                hasAuthenticated = true;
                break;
            }
        }

        if (wasAuthenticated && !hasAuthenticated) {
            throw new InvalidOperationException("Caller identity downgrade is not permitted.");
        }

        return new RequestIdentity(identities);
    }

    /// <summary>Validates structural invariants of a deserialized identity snapshot.</summary>
    public void Validate() {
        if (Identities is null) {
            throw new InvalidDataException("Invalid identity snapshot.");
        }

        for (var i = 0; i < Identities.Count; i++) {
            var snapshot = Identities[i];
            if (snapshot is null
             || snapshot.Claims is null
             || string.IsNullOrEmpty(snapshot.NameType)
             || string.IsNullOrEmpty(snapshot.RoleType)) {
                throw new InvalidDataException("Invalid identity snapshot.");
            }

            if (snapshot.AuthenticationType is not null && string.IsNullOrWhiteSpace(snapshot.AuthenticationType)) {
                throw new InvalidDataException("Invalid authentication type in identity snapshot.");
            }

            for (var j = 0; j < snapshot.Claims.Count; j++) {
                var item = snapshot.Claims[j];
                if (item is null
                 || string.IsNullOrEmpty(item.Type)
                 || item.Value is null
                 || string.IsNullOrEmpty(item.ValueType)
                 || string.IsNullOrEmpty(item.Issuer)
                 || string.IsNullOrEmpty(item.OriginalIssuer)) {
                    throw new InvalidDataException("Invalid claim in identity snapshot.");
                }

                if (item.Properties is not null) {
                    foreach (var pair in item.Properties) {
                        if (string.IsNullOrEmpty(pair.Key) || pair.Value is null) {
                            throw new InvalidDataException("Invalid claim property in identity snapshot.");
                        }
                    }
                }
            }
        }
    }

    /// <summary>Reconstructs the <see cref="ClaimsPrincipal" /> preserving all identities, claim metadata, and roles.</summary>
    public ClaimsPrincipal Restore() {
        Validate();

        if (Identities.Count == 0) {
            return new ClaimsPrincipal();
        }

        var restored = new List<ClaimsIdentity>(Identities.Count);
        for (var i = 0; i < Identities.Count; i++) {
            var snapshot = Identities[i];
            var identity = new ClaimsIdentity(snapshot.AuthenticationType, snapshot.NameType, snapshot.RoleType);
            for (var j = 0; j < snapshot.Claims.Count; j++) {
                var item  = snapshot.Claims[j];
                var claim = new Claim(item.Type, item.Value, item.ValueType, item.Issuer, item.OriginalIssuer, identity);
                if (item.Properties is not null) {
                    foreach (var pair in item.Properties) {
                        claim.Properties.Add(pair.Key, pair.Value);
                    }
                }

                identity.AddClaim(claim);
            }

            restored.Add(identity);
        }

        return new ClaimsPrincipal(restored);
    }
}
