using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Managers;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceIntrospectionProtectedResource{TApp}" />.</summary>
public static class AdviceIntrospectionProtectedResource
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>
///     Admits confidential applications with the introspection endpoint permission before token lookup.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
public sealed class AdviceIntrospectionAdmission<TApp>(IApplicationManager<TApp> manager)
    : IIntrospectionAdmissionAdvisor<TApp>
    where TApp : SchemataApplication
{
    /// <inheritdoc />
    public int Order => Orders.Base;

    /// <inheritdoc />
    public async Task<AdviseResult> AdviseAsync(AdviceContext ctx, TApp application, CancellationToken ct = default) {
        if (!application.IsConfidential) {
            throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.CLIENT_SECRET_REQUIRED, code: 401);
        }

        await Permissions.RequireAsync(manager, application, PermissionPrefixes.Endpoint + Endpoints.Introspect, ct, code: 403);
        return AdviseResult.Continue;
    }
}

/// <summary>
///     Applies the deployment's caller-to-resource mapping from
///     <see cref="SchemataAuthorizationOptions.IntrospectionResourceAudiences" /> per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc7662.html#section-2">
///         RFC 7662 §2
///     </seealso>
///     : an access token is active only when at least one of its verified <c>aud</c> values names a
///     resource the caller represents, otherwise the response is the opaque <c>{ "active": false }</c>.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <remarks>
///     The caller-to-resource mapping deliberately applies only to access tokens; other token types
///     continue under their token-validity policy.
/// </remarks>
public sealed class AdviceIntrospectionProtectedResource<TApp>(
    IOptions<SchemataAuthorizationOptions> options
) : IIntrospectionAdvisor<TApp>
    where TApp : SchemataApplication
{
    #region IIntrospectionAdvisor<TApp> Members

    public int Order => AdviceIntrospectionProtectedResource.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext              ctx,
        IntrospectionContext<TApp> introspection,
        CancellationToken          ct = default
    ) {
        if (introspection.Token?.Type != TokenTypes.AccessToken) {
            return Task.FromResult(AdviseResult.Continue);
        }

        var caller = introspection.Application?.ClientId;
        var applicable = !string.IsNullOrWhiteSpace(caller)
                      && options.Value.IntrospectionResourceAudiences.TryGetValue(caller, out var audiences)
                      && audiences.Count > 0
                      && introspection.Principal?.FindAll(Claims.Audience).Any(a => audiences.Contains(a.Value)) == true;
        return Task.FromResult(applicable ? AdviseResult.Continue : AdviseResult.Block);
    }

    #endregion
}
