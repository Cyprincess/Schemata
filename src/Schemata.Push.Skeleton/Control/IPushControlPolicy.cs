using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton.Commands;

namespace Schemata.Push.Skeleton.Control;

/// <summary>
///     Provider-specific control-plane send policy registered by provider name with keyed DI.
///     Authorizes whether a caller principal may submit a notification to that provider through the
///     control plane.
/// </summary>
public interface IPushControlPolicy
{
    /// <summary>
    ///     Evaluates the normalized submission, including its mode and timing. Throw
    ///     <see cref="Schemata.Abstractions.Exceptions.PermissionDeniedException" /> to exclude this provider.
    /// </summary>
    ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default);
}
