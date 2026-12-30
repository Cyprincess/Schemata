using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;

namespace Schemata.Scim.Services;

/// <summary>Repository-backed provisioning binding owner.</summary>
public sealed class ScimBindingStore(IServiceProvider services) : IScimBindingStore
{
    private IRepository<ScimProvisioningBinding>? _reads;

    public Task<ScimProvisioningBinding?> FindByExternalIdAsync(
        string resourceType, string provisioningDomain, string externalId, CancellationToken ct
    ) => FindByExternalIdAsync(resourceType, provisioningDomain, externalId, ct, null);

    private Task<ScimProvisioningBinding?> FindByExternalIdAsync(
        string resourceType, string provisioningDomain, string externalId, CancellationToken ct, IUnitOfWork? transaction
    ) => FindAsync(binding => binding.ResourceType == resourceType
                          && binding.ProvisioningDomain == provisioningDomain
                          && binding.ExternalId == externalId, ct, transaction);

    public Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, CancellationToken ct
    ) => FindByEntityUidAsync(resourceType, entityUid, provisioningDomain, ct, null);

    public Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, IUnitOfWork transaction, CancellationToken ct
    ) => FindByEntityUidAsync(resourceType, entityUid, provisioningDomain, ct, transaction);

    private Task<ScimProvisioningBinding?> FindByEntityUidAsync(
        string resourceType, Guid entityUid, string provisioningDomain, CancellationToken ct, IUnitOfWork? transaction
    ) => FindAsync(binding => binding.ResourceType == resourceType
                          && binding.EntityUid == entityUid
                          && binding.ProvisioningDomain == provisioningDomain, ct, transaction);

    public Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, CancellationToken ct
    ) => ListByEntityUidAsync(resourceType, entityUid, ct, null);

    public Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, IUnitOfWork transaction, CancellationToken ct
    ) => ListByEntityUidAsync(resourceType, entityUid, ct, transaction);

    private Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidAsync(
        string resourceType, Guid entityUid, CancellationToken ct, IUnitOfWork? transaction
    ) => ListAsync(binding => binding.ResourceType == resourceType && binding.EntityUid == entityUid, ct, transaction);

    public async Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByDomainAsync(
        string resourceType, string provisioningDomain, CancellationToken ct
    ) {
        var rows = await ListAsync(binding => binding.ResourceType == resourceType
                                           && binding.ProvisioningDomain == provisioningDomain, ct);
        return rows.ToDictionary(binding => binding.EntityUid);
    }

    public async Task<IReadOnlyDictionary<Guid, ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, string provisioningDomain, IReadOnlyCollection<Guid> entityUids, CancellationToken ct,
        IUnitOfWork? transaction = null
    ) {
        if (entityUids.Count == 0) {
            return new Dictionary<Guid, ScimProvisioningBinding>();
        }

        var uids = entityUids is Guid[] existing ? existing : [.. entityUids];
        var rows = await ListAsync(binding => binding.ResourceType == resourceType
                                           && binding.ProvisioningDomain == provisioningDomain
                                           && uids.Contains(binding.EntityUid), ct, transaction);
        return rows.ToDictionary(binding => binding.EntityUid);
    }

    public Task<IReadOnlyList<ScimProvisioningBinding>> ListByEntityUidsAsync(
        string resourceType, IReadOnlyCollection<Guid> entityUids, CancellationToken ct
    ) {
        if (entityUids.Count == 0) {
            return Task.FromResult<IReadOnlyList<ScimProvisioningBinding>>([]);
        }

        var uids = entityUids is Guid[] existing ? existing : [.. entityUids];
        return ListAsync(binding => binding.ResourceType == resourceType && uids.Contains(binding.EntityUid), ct);
    }

    public async Task EnsureAvailableAsync(
        string resourceType, string provisioningDomain, string? externalId, Guid? entityUid, IUnitOfWork transaction, CancellationToken ct
    ) {
        if (externalId is null) {
            return;
        }

        var existing = await FindByExternalIdAsync(resourceType, provisioningDomain, externalId, ct, transaction);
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
        if (await JoinRepository(transaction).AddAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding was not staged.");
        }
    }

    public async Task UpdateAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct) {
        if (await JoinRepository(transaction).UpdateAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding update was not staged.");
        }
    }

    public async Task RemoveAsync(ScimProvisioningBinding binding, IUnitOfWork transaction, CancellationToken ct) {
        if (await JoinRepository(transaction).RemoveAsync(binding, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The SCIM provisioning binding removal was not staged.");
        }
    }

    private Task<ScimProvisioningBinding?> FindAsync(
        Expression<Func<ScimProvisioningBinding, bool>> filter, CancellationToken ct, IUnitOfWork? transaction
    ) {
        var repository = transaction is null ? ReadRepository : JoinRepository(transaction);
        return repository.SingleOrDefaultAsync(q => ReadQuery(repository, q.Where(filter), transaction), ct,
            new(IgnoreCache: transaction is not null)).AsTask();
    }

    private async Task<IReadOnlyList<ScimProvisioningBinding>> ListAsync(
        Expression<Func<ScimProvisioningBinding, bool>> filter, CancellationToken ct, IUnitOfWork? transaction = null
    ) {
        var repository = transaction is null ? ReadRepository : JoinRepository(transaction);
        return await repository.ListAsync(q => ReadQuery(repository, q.Where(filter), transaction), ct,
            new(IgnoreCache: transaction is not null)).ToListAsync(ct);
    }

    private static IQueryable<ScimProvisioningBinding> ReadQuery(
        IRepository<ScimProvisioningBinding> repository,
        IQueryable<ScimProvisioningBinding> query,
        IUnitOfWork? transaction
    ) {
        if (transaction is not null) {
            return query;
        }

        return repository is RepositoryBase<ScimProvisioningBinding> source
            ? source.AsDetachedQuery(query)
            : query.Select(binding => new ScimProvisioningBinding {
                ResourceType = binding.ResourceType,
                EntityUid = binding.EntityUid,
                ProvisioningDomain = binding.ProvisioningDomain,
                ExternalId = binding.ExternalId,
            });
    }

    private IRepository<ScimProvisioningBinding> ReadRepository =>
        _reads ??= services.GetRequiredService<IRepository<ScimProvisioningBinding>>();

    private IRepository<ScimProvisioningBinding> JoinRepository(IUnitOfWork transaction) {
        var repository = services.GetRequiredService<IRepository<ScimProvisioningBinding>>();
        repository.Join(transaction);
        return repository;
    }
}
