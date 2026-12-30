using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton;

namespace Schemata.Authorization.Scim.Services;

internal sealed class DefaultScimApplicationPermissionAuthorizer(IPermissionMatcher? matcher = null)
    : IScimApplicationPermissionAuthorizer
{
    public const string Permission = "scim.applications.write_permissions";
    public const string TakeoverPermission = "scim.applications.take_over";

    public Task<bool> AuthorizeAsync(
        ClaimsPrincipal principal, SchemataApplication application, ScimApplicationChange change, CancellationToken ct
    ) {
        return Task.FromResult(
            principal.Identities.Any(identity => identity.IsAuthenticated)
            && matcher is not null
            && (!change.IsUnbound || matcher.IsMatch(principal, TakeoverPermission))
            && (change.AddedPermissions.Count == 0 && change.RemovedPermissions.Count == 0 || matcher.IsMatch(principal, Permission)));
    }
}
