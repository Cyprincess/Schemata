using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton.Control;

/// <summary>
///     Provider-specific control-plane admission for enrollment, restoration and changes to
///     binding material, registered by provider name with keyed DI.
/// </summary>
public interface IPushSubscriptionControlPolicy
{
    /// <summary>
    ///     Validates caller eligibility, registration key, and allowed non-sensitive metadata before
    ///     persisting a personal subscription. Throws a domain authorization error on denial.
    /// </summary>
    ValueTask AuthorizeCreateAsync(
        ClaimsPrincipal?                      principal,
        string                                owner,
        string                                providerKey,
        IReadOnlyDictionary<string, string?>? metadata,
        CancellationToken                     ct = default
    );
}
