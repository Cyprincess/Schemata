using System;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Security.Foundation.Services;

/// <summary>Applies key publication and retirement rules independently of material format.</summary>
public static class SecurityKeyLifecycle
{
    /// <summary>Returns whether a retired row remains within its verification or decryption window.</summary>
    /// <param name="security">Security row to inspect.</param>
    /// <param name="now">Current UTC instant.</param>
    /// <param name="retention">Retention interval measured from <see cref="SchemataSecurity.RetirementTime" />.</param>
    /// <remarks>A row without a retirement timestamp has no retention boundary.</remarks>
    public static bool IsRetained(SchemataSecurity security, DateTimeOffset now, TimeSpan retention) {
        if (security.Status != SecurityConstants.Statuses.Retired) {
            return false;
        }

        return security.RetirementTime is not { } retired || now.UtcDateTime < retired.Add(retention);
    }

    /// <summary>A valid key is active from its activation instant up to, but excluding, its retirement instant.</summary>
    public static bool IsActive(SchemataSecurity security, DateTimeOffset now) =>
        security.Status == SecurityConstants.Statuses.Valid && IsEffective(security, now.UtcDateTime);

    /// <summary>Returns whether a key's usage, status, and timestamps permit public distribution.</summary>
    /// <remarks>The publisher still needs to select public material that can serve the declared use.</remarks>
    public static bool CanPublish(SchemataSecurity security, DateTimeOffset now, TimeSpan retention) =>
        security.Usage switch {
            SecurityConstants.Usages.Encryption => IsActive(security, now),
            SecurityConstants.Usages.Signing => security.Status switch {
                SecurityConstants.Statuses.Staged => IsEffective(security, now.UtcDateTime),
                SecurityConstants.Statuses.Retired => !(security.ActivationTime > now.UtcDateTime)
                                                    && IsRetained(security, now, retention),
                _ => IsActive(security, now),
            },
            _ => false,
        };

    private static bool IsEffective(SchemataSecurity security, DateTime now) =>
        !(security.ActivationTime > now) && !(security.RetirementTime <= now);
}
