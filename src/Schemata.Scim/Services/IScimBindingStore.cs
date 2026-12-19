using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;

namespace Schemata.Scim.Services;

/// <summary>Reads and stages provisioning bindings without owning transaction completion.</summary>
public interface IScimBindingStore
{
    Task<ScimProvisioningBinding?> FindByExternalIdAsync(
        string resourceType, string provisioningDomain, string externalId, CancellationToken ct);

    Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, CancellationToken ct);

    Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, IUnitOfWork transaction, CancellationToken ct);

    Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, CancellationToken ct);

    Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, IUnitOfWork transaction, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByDomainAsync(
        string resourceType, string provisioningDomain, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, string provisioningDomain, IReadOnlyCollection<Guid> entityUids, CancellationToken ct,
        IUnitOfWork? transaction = null);

    Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, IReadOnlyCollection<Guid> entityUids, CancellationToken ct);

    Task EnsureAvailableAsync(
        string resourceType, string provisioningDomain, string? externalId, Guid? entityUid, IUnitOfWork transaction, CancellationToken ct);

    Task SyncAsync(
        string resourceType, Guid entityUid, string provisioningDomain, string? externalId,
        ScimProvisioningBinding? current, IUnitOfWork transaction, CancellationToken ct);

    Task StageAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct);

    Task UpdateAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct);

    Task RemoveAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct);
}
