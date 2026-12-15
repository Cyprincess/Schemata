using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceRequestEndpointPermission{TApp}" />.</summary>
public static class AdviceRequestEndpointPermission
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>Checks that the application has the <c>endpoint:token</c> permission to access the token endpoint.</summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <seealso cref="AdviceRequestGrantPermission{TApp}" />
public sealed class AdviceRequestEndpointPermission<TApp>(IApplicationManager<TApp> manager) : ITokenRequestAdvisor<TApp>
    where TApp : SchemataApplication
{
    #region ITokenRequestAdvisor<TApp> Members

    public int Order => AdviceRequestEndpointPermission.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext             ctx,
        TokenRequestContext<TApp> request,
        CancellationToken         ct = default
    ) {
        var application = request.Application
            ?? throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        await Permissions.RequireAsync(manager, application, PermissionPrefixes.Endpoint + Endpoints.Token, ct, code: 403);

        return AdviseResult.Continue;
    }

    #endregion
}
