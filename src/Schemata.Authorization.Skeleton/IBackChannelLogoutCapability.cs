#nullable enable

using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Authorization.Skeleton;

/// <summary>Reports whether an <see cref="ILogoutNotifier" /> supports OIDC Back-Channel Logout.</summary>
/// <param name="Supported"><see langword="true" /> when the notifier can perform back-channel logout.</param>
/// <param name="SessionSupported"><see langword="true" /> when the notifier supports the <c>sid</c> claim in logout tokens.</param>
public readonly record struct BackChannelLogoutSupport(bool Supported, bool SessionSupported);

/// <summary>
///     Optional capability contract implemented by <see cref="ILogoutNotifier" /> instances that
///     contribute back-channel logout metadata to OIDC Discovery.
/// </summary>
public interface IBackChannelLogoutCapability
{
    /// <summary>Returns the notifier's current back-channel logout support in the active scope.</summary>
    ValueTask<BackChannelLogoutSupport> GetSupportAsync(CancellationToken ct = default);
}
