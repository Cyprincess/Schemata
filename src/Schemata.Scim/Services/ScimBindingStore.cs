using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Scim;
using Schemata.Scim.Entities;

namespace Schemata.Scim.Services;

/// <summary>Repository-backed provisioning binding owner.</summary>
public sealed class ScimBindingStore(IRepository<ScimProvisioningBinding> repository) : IScimBindingStore
{
    public Task<ScimProvisioningBinding?> FindByExternalIdAsync(
        string resourceType, string provisioningDomain, string externalId, CancellationToken ct
    ) {
        return FindByExternalIdAsync(resourceType, provisioningDomain, externalId, ct, default);
    }

    private Task<ScimProvisioningBinding?> FindByExternalIdAsync(
        string resourceType, string provisioningDomain, string externalId, CancellationToken ct, QueryOptions options
    ) {
        return repository.SingleOrDefaultAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                                   && binding.ProvisioningDomain == provisioningDomain
                                                                   && binding.ExternalId == externalId), ct, options)
                       .AsTask();
    }

    public Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, CancellationToken ct
    ) {
        return repository.SingleOrDefaultAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                                   && binding.EntityUid == entityUid
                                                                   && binding.ProvisioningDomain == provisioningDomain), ct)
                       .AsTask();
    }

    public Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, IUnitOfWork transaction, CancellationToken ct
    ) {
        repository.Join(transaction);
        return FindByEntityUidAsync(resourceType, entityUid, provisioningDomain, ct);
    }

    public async Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, CancellationToken ct
    ) {
        return await ListByEntityUidAsync(resourceType, entityUid, ct, default);
    }

    private async Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, CancellationToken ct, QueryOptions options
    ) {
        return await repository.ListAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                               && binding.EntityUid == entityUid), ct, options)
                               .ToListAsync(ct);
    }

    public Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, IUnitOfWork transaction, CancellationToken ct
    ) {
        repository.Join(transaction);
        return ListByEntityUidAsync(resourceType, entityUid, ct, new(IgnoreCache: true));
    }

    public async Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByDomainAsync(
        string resourceType, string provisioningDomain, CancellationToken ct
    ) {
        var rows = await repository.ListAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                                   && binding.ProvisioningDomain == provisioningDomain), ct)
                                   .ToListAsync(ct);
        return rows.ToDictionary(binding => binding.EntityUid);
    }

    public async Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, string provisioningDomain, IReadOnlyCollection<Guid> entityUids, CancellationToken ct,
        IUnitOfWork? transaction = null
    ) {
        if (entityUids.Count == 0) {
            return new Dictionary<Guid, ScimProvisioningBinding>();
        }

        if (transaction is not null) {
            repository.Join(transaction);
        }

        var uids = entityUids is Guid[] existing ? existing : [.. entityUids];
        var rows = await repository.ListAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                                   && binding.ProvisioningDomain == provisioningDomain
                                                                   && uids.Contains(binding.EntityUid)), ct,
            new(IgnoreCache: transaction is not null)).ToListAsync(ct);
        return rows.ToDictionary(binding => binding.EntityUid);
    }

    public async Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, IReadOnlyCollection<Guid> entityUids, CancellationToken ct
    ) {
        if (entityUids.Count == 0) {
            return [];
        }

        var uids = entityUids is Guid[] existing ? existing : [.. entityUids];
        return await repository.ListAsync(q => q.Where(binding => binding.ResourceType == resourceType
                                                               && uids.Contains(binding.EntityUid)), ct)
                               .ToListAsync(ct);
    }

    public async Task EnsureAvailableAsync(
        string resourceType, string provisioningDomain, string? externalId, Guid? entityUid, IUnitOfWork transaction, CancellationToken ct
    ) {
        if (externalId is null) {
            return;
        }

        repository.Join(transaction);
        var existing = await FindByExternalIdAsync(resourceType, provisioningDomain, externalId, ct, new(IgnoreCache: true));
        if (existing is not null && existing.EntityUid != entityUid) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness,
                "The externalId is already provisioned in this domain.");
        }
    }

    public async Task SyncAsync(
        string resourceType,
        Guid entityUid,
        string provisioningDomain,
        string? externalId,
        ScimProvisioningBinding? current,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        if (current is not null) {
            if (string.Equals(current.ExternalId, externalId, StringComparison.Ordinal)) {
                return;
            }

            current.ExternalId = externalId;
            await UpdateAsync(current, transaction, ct);
            return;
        }

        await StageAsync(new() {
            ResourceType = resourceType,
            EntityUid = entityUid,
            ProvisioningDomain = provisioningDomain,
            ExternalId = externalId,
        }, transaction, ct);
    }

    public async Task StageAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct) {
        repository.Join(transaction);
        if (await repository.AddAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding was not staged.");
        }
    }

    public async Task UpdateAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct) {
        repository.Join(transaction);
        if (await repository.UpdateAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding update was not staged.");
        }
    }

    public async Task RemoveAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct) {
        repository.Join(transaction);
        if (await repository.RemoveAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding removal was not staged.");
        }
    }
}
