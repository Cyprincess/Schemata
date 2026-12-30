using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Resolves a versioned content reference to immutable inline <see cref="PushContent" /> for one
///     bound endpoint during execution.
/// </summary>
public interface IPushContentResolver
{
    /// <summary>
    ///     Resolves <paramref name="reference" /> for <paramref name="endpoint" /> without falling
    ///     back to a different version or chaining to another reference contract.
    /// </summary>
    ValueTask<PushContent> ResolveAsync(PushContent reference, PushEndpoint endpoint, CancellationToken ct = default);
}
