#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.Repository;
using Schemata.Scim.Services;

namespace Schemata.Authorization.Scim.Services;

internal sealed class ScimApplicationBindingCleanup<TApp>(IScimBindingStore bindings) : IApplicationDeletion<TApp>
    where TApp : SchemataApplication
{
    public Task StageAsync(TApp application, IUnitOfWork transaction, CancellationToken ct) =>
        bindings.RemoveBindingsAsync(ScimApplicationSchema.ResourceType.Name, application.Uid, transaction, ct);
}
