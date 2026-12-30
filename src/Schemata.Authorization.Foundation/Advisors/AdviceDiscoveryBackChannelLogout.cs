using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>
///     Adds back-channel logout capabilities to the discovery document, per
///     <seealso href="https://openid.net/specs/openid-connect-backchannel-1_0.html">OpenID Connect Back-Channel Logout 1.0</seealso>
///     .
/// </summary>
/// <remarks>
///     Queries actual <see cref="ILogoutNotifier" /> instances implementing
///     <see cref="IBackChannelLogoutCapability" /> in the current scope and aggregates only those
///     reporting <see cref="BackChannelLogoutSupport.Supported" />.
/// </remarks>
/// <seealso cref="AdviceDiscoveryFrontChannelLogout" />
public sealed class AdviceDiscoveryBackChannelLogout : IDiscoveryAdvisor
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = AdviceDiscoveryFrontChannelLogout.DefaultOrder + 10_000_000;

    #region IDiscoveryAdvisor Members

    public int Order => DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        DiscoveryContext  discovery,
        CancellationToken ct = default
    ) {
        var supported        = false;
        var sessionSupported = false;

        foreach (var notifier in ctx.ServiceProvider.GetServices<ILogoutNotifier>()) {
            if (notifier is not IBackChannelLogoutCapability capability) {
                continue;
            }

            var support = await capability.GetSupportAsync(ct);
            if (!support.Supported) {
                continue;
            }

            supported = true;
            if (support.SessionSupported) {
                sessionSupported = true;
            }
        }

        if (supported) {
            var document = discovery.Document ??= new();
            document.BackchannelLogoutSupported        = true;
            document.BackchannelLogoutSessionSupported = sessionSupported;
        }

        return AdviseResult.Continue;
    }

    #endregion
}
