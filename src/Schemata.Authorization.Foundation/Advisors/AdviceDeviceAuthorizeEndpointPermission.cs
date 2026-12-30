using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceDeviceAuthorizeEndpointPermission{TApp}" />.</summary>
public static class AdviceDeviceAuthorizeEndpointPermission
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>
///     Checks that the application has the <c>endpoint:device_authorization</c> permission to access the device
///     authorization endpoint, per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc8628.html#section-3.1">
///         RFC 8628: OAuth 2.0 Device Authorization
///         Grant §3.1: Device Authorization Request
///     </seealso>
///     .
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
public sealed class AdviceDeviceAuthorizeEndpointPermission<TApp>(IApplicationManager<TApp> manager) : IDeviceAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication
{
    #region IDeviceAuthorizeAdvisor<TApp> Members

    public int Order => AdviceDeviceAuthorizeEndpointPermission.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                     ctx,
        DeviceAuthorizeContext<TApp>      request,
        CancellationToken                 ct = default
    ) {
        if (request.Application is not { } application) {
            return AdviseResult.Block;
        }

        await Permissions.RequireAsync(manager, application, PermissionPrefixes.Endpoint + Endpoints.Device, ct, code: 403);

        return AdviseResult.Continue;
    }

    #endregion
}
