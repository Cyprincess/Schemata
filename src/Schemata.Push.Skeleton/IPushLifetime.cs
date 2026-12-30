using System;

namespace Schemata.Push.Skeleton;

/// <summary>Derives a provider-specific default delivery deadline at submission time.</summary>
public interface IPushLifetime
{
    /// <summary>Returns the provider's delivery expiry for a submission at <paramref name="submittedAt" />, or <see langword="null" /> when unconstrained.</summary>
    DateTimeOffset? GetExpiry(DateTimeOffset submittedAt, PushOptions options);
}
