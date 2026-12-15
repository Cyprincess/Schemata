using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Entities;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Abstractions.Advisors;

namespace Schemata.Resource.Foundation;

/// <summary>
///     Built-in AIP-164 handler that restores a soft-deleted resource.
/// </summary>
/// <typeparam name="TEntity">The soft-deletable resource entity type.</typeparam>
/// <typeparam name="TDetail">The resource detail response type.</typeparam>
/// <seealso href="https://google.aip.dev/164">AIP-164: Soft delete</seealso>
public sealed class UndeleteHandler<TEntity, TDetail>
    : IRequestHandler<UndeleteResourceRequest<TEntity, TDetail>, TDetail?>
    where TEntity : class, ICanonicalName, ISoftDelete
    where TDetail : class, ICanonicalName
{
    private readonly ISimpleMapper             _mapper;
    private readonly IResourceMutation<TEntity> _mutation;
    private readonly IRepository<TEntity>      _repository;

    /// <summary>
    ///     Initializes the built-in undelete handler.
    /// </summary>
    /// <param name="repository">The repository for the target resource.</param>
    /// <param name="mutation">The resource mutation owner persisting the restore.</param>
    /// <param name="mapper">The mapper that creates the detail response.</param>
    public UndeleteHandler(IRepository<TEntity> repository, IResourceMutation<TEntity> mutation, ISimpleMapper mapper) {
        _repository = repository;
        _mutation   = mutation;
        _mapper     = mapper;
    }

    public async Task<TDetail?> HandleAsync(
        UndeleteResourceRequest<TEntity, TDetail> request,
        AdviceContext                             context,
        CancellationToken                         ct = default
    ) {
        var entity = await _repository.SingleOrDefaultAsync(
            q => q.Where(e => e.CanonicalName == request.CanonicalName), ct,
            new QueryOptions(IgnoreSoftDelete: true));

        if (entity is null) {
            throw SchemataResourceErrors.NotFound<TEntity>(request.CanonicalName);
        }

        if (entity.DeleteTime is null) {
            throw SchemataResourceErrors.AlreadyExists<TEntity>(
                request.CanonicalName,
                "Resource is not deleted.");
        }

        entity.DeleteTime = null;
        entity.PurgeTime  = null;

        await using var transaction = _repository.Begin(_mutation.GetIsolationLevel(Operations.Undelete));
        var response = await MutateUndeleteAsync(entity, transaction, ct);
        await transaction.CommitAsync(ct);
        return response;
    }

    private async Task<TDetail?> MutateUndeleteAsync(TEntity entity, IUnitOfWork transaction, CancellationToken ct) {
        var outcome = await _mutation.UpdateAsync(entity, transaction, Operations.Undelete, ct);

        // An advisor handled the restore without staging: no restored detail exists to report,
        // and the transport renders the absent detail as no content.
        if (outcome == MutationResult.NoWrite) {
            return null;
        }

        // The detail is mapped before this dispatch's commit, so a mapper failure rolls the restore
        // back instead of reporting an error for a persisted restore.
        var map = _mapper.Map<TEntity, TDetail>(entity);
        if (map is null) {
            throw new InvalidOperationException(
                $"Could not map '{typeof(TEntity).FullName}' to '{typeof(TDetail).FullName}'."
            );
        }

        transaction.AddSavePreparation(() => {
            if (entity is IConcurrency source && map is IConcurrency stamped) {
                stamped.Timestamp = source.Timestamp;
            }
        });

        return map;
    }
}
