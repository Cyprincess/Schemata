using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton.Commands;

namespace Schemata.Push.Skeleton.Control;

/// <summary>Authorizes a normalized audience before Push reads subscriptions or creates an execution.</summary>
public interface IPushAudiencePolicy
{
    /// <summary>
    ///     Throw to reject this submission. Broadcast requires an installed policy, including on
    ///     trusted direct calls, where <see cref="SendPushRequest.ControlPrincipal" /> is null.
    /// </summary>
    ValueTask AuthorizeAsync(SendPushRequest request, CancellationToken ct = default);
}
