using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Authorization.Scim.Services;

/// <summary>Authorizes changes to SCIM OAuth application permissions.</summary>
public interface IScimApplicationPermissionAuthorizer
{
    /// <summary>Determines whether <paramref name="principal" /> may create or alter application permissions.</summary>
    Task<bool> AuthorizeAsync(ClaimsPrincipal principal, CancellationToken ct);
}
