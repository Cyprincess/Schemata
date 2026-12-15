using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Security.Skeleton;

namespace Schemata.Authorization.Scim.Services;

internal sealed class DefaultScimApplicationPermissionAuthorizer(IPermissionMatcher? matcher = null)
    : IScimApplicationPermissionAuthorizer
{
    public const string Permission = "scim.applications.write_permissions";

    public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, CancellationToken ct) {
        return Task.FromResult(
            principal.Identities.Any(identity => identity.IsAuthenticated)
            && matcher is not null
            && matcher.IsMatch(principal, Permission));
    }
}
