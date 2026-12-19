#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

namespace Schemata.Scim.Services;

/// <summary>Coordinates binding removal for domain deletion lifecycles.</summary>
public static class ScimBindingStoreExtensions
{
    /// <summary>Removes all bindings for a deleted resource in the caller's unit of work.</summary>
    /// <param name="store">The provisioning binding store.</param>
    /// <param name="resourceType">The SCIM resource type.</param>
    /// <param name="entityUid">The deleted resource's identifier.</param>
    /// <param name="transaction">The caller's unit of work.</param>
    /// <param name="ct">A cancellation token.</param>
    public static async Task RemoveBindingsAsync(
        this IScimBindingStore store, string resourceType, Guid entityUid, IUnitOfWork transaction, CancellationToken ct
    ) {
        var bindings = await store.ListByEntityUidAsync(resourceType, entityUid, transaction, ct);
        foreach (var binding in bindings) {
            await store.RemoveAsync(binding, transaction, ct);
        }
    }
}
