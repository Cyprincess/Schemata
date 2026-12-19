using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Adds back-channel logout capabilities to the discovery document, per
///     <seealso href="https://openid.net/specs/openid-connect-backchannel-1_0.html">OpenID Connect Back-Channel Logout 1.0</seealso>
///     .
/// </summary>
/// <remarks>
///     Advertises the built-in notifier when the scheduler is installed.
/// </remarks>
/// <seealso cref="AdviceDiscoveryFrontChannelLogout" />
public sealed class AdviceDiscoveryBackChannelLogout(IServiceProviderIsService installed) : IDiscoveryAdvisor
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = AdviceDiscoveryFrontChannelLogout.DefaultOrder + 10_000_000;

    #region IDiscoveryAdvisor Members

    public int Order => DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        DiscoveryContext  discovery,
        CancellationToken ct = default
    ) {
        if (installed.IsService(typeof(IScheduler))) {
            var document = discovery.Document ??= new();
            document.BackchannelLogoutSupported = true;
            document.BackchannelLogoutSessionSupported = true;
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
