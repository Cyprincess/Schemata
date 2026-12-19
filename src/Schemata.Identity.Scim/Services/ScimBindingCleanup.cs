#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Scim.Services;

namespace Schemata.Identity.Scim.Services;

internal sealed class ScimUserBindingCleanup<TUser>(IScimBindingStore bindings) : IIdentityDeletion<TUser>
    where TUser : SchemataUser
{
    public Task StageAsync(TUser user, IUnitOfWork transaction, CancellationToken ct) =>
        bindings.RemoveBindingsAsync(ScimUserMapper.ResourceType.Name, user.Uid, transaction, ct);
}

internal sealed class ScimGroupBindingCleanup<TRole>(IScimBindingStore bindings) : IIdentityDeletion<TRole>
    where TRole : SchemataRole
{
    public Task StageAsync(TRole role, IUnitOfWork transaction, CancellationToken ct) =>
        bindings.RemoveBindingsAsync(ScimGroupMapper.ResourceType.Name, role.Uid, transaction, ct);
}
