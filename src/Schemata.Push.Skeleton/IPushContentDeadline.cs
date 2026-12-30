using System;

namespace Schemata.Push.Skeleton;

/// <summary>Derives an optional content-owned expiration deadline for a registered content contract.</summary>
public interface IPushContentDeadline
{
    /// <summary>Returns the content's expiration deadline, or <see langword="null" /> when unconstrained.</summary>
    DateTimeOffset? GetExpiresAt(PushContent content);
}
