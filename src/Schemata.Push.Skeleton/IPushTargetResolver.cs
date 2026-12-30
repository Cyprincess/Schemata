using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Expands an explicitly named custom audience into versioned <see cref="PushEndpoint" /> targets
///     and rechecks per-endpoint eligibility. Registered by provider name and custom kind via keyed DI.
/// </summary>
public interface IPushTargetResolver
{
    /// <summary>Resolves <paramref name="target" /> into zero or more version-bound endpoints for this provider.</summary>
    ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(PushTarget target, CancellationToken ct = default);

    /// <summary>
    ///     Rechecks whether <paramref name="endpoint" /> remains eligible at its bound version.
    ///     Returns <see langword="null" /> when eligible, or a preflight non-sent status when ineligible.
    /// </summary>
    ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, CancellationToken ct = default);
}
