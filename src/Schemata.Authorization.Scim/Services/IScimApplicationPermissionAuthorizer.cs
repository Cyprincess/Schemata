using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;

namespace Schemata.Authorization.Scim.Services;

/// <summary>The proposed operation on a SCIM application's provisioning ownership or permissions.</summary>
public sealed record ScimApplicationChange(
    Operations Operation,
    string ProvisioningDomain,
    bool IsUnbound,
    string? ExternalId,
    RegisterRequest? Metadata,
    IReadOnlyList<string> AddedPermissions,
    IReadOnlyList<string> RemovedPermissions
);

/// <summary>Authorizes unbound application writes and changes to protected OAuth application permissions.</summary>
public interface IScimApplicationPermissionAuthorizer
{
    /// <summary>Evaluates the proposed change against the target application's current state.</summary>
    Task<bool> AuthorizeAsync(ClaimsPrincipal principal, SchemataApplication application, ScimApplicationChange change, CancellationToken ct);
}
