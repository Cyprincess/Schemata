using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton.Control;

/// <summary>Host policy for admitting a caller's explicit subscription memberships.</summary>
public interface IPushSubscriptionMembershipPolicy
{
    /// <summary>
    ///     Authorizes the normalized additions in the specified owner domain.
    ///     Trusted owner-based enrollment and rebinding pass a null principal.
    /// </summary>
    ValueTask AuthorizeJoinAsync(ClaimsPrincipal? principal, string owner, string provider,
        IReadOnlyList<string> channels, IReadOnlyList<string> topics, CancellationToken ct = default);
}
