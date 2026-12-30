using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;

namespace Schemata.Authorization.Skeleton;

/// <summary>Sends prepared front-channel and back-channel logout notifications.</summary>
public interface ILogoutNotifier
{
    /// <summary>Captures relying-party notification evidence before session invalidation.</summary>
    Task<LogoutNotificationSnapshot> PrepareAsync(
        string? subject, string? session, CancellationToken ct = default);

    /// <summary>
    ///     Dispatches a captured snapshot after invalidation in the current execution scope.
    ///     Back-channel notifications finish before returning when the snapshot includes an RP return URI.
    /// </summary>
    Task DispatchAsync(LogoutNotificationSnapshot snapshot, AdviceContext parent, CancellationToken ct = default);
}