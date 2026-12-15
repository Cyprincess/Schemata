using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

namespace Schemata.Entity.EntityFrameworkCore;

internal interface IEfCoreOriginalStateRepository<TEntity>
    where TEntity : class
{
    IQueryable<TEntity>? FindAdmission(TEntity entity);

    Task<OriginalResult<TResult>> ReadAdmittedAsync<TResult>(
        IQueryable<TEntity>                admitted,
        Expression<Func<TEntity, bool>>    keys,
        Expression<Func<TEntity, TResult>> projection,
        QueryOptions                       options,
        CancellationToken                  ct
    );
}

/// <summary>
///     EF Core implementation of <see cref="IOriginalStateReader{TEntity}" /> that reads in-flight
///     <c>Added</c> snapshots captured by the repository's context lease before
///     falling back to querying persisted rows.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public sealed class EfCoreOriginalStateReader<TEntity>
    : IOriginalStateReader<TEntity>
    where TEntity : class
{
    public async ValueTask<OriginalResult<TResult>> ReadOriginalAsync<TResult>(
        IRepository<TEntity>               repository,
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct      = default,
        QueryOptions                       options = default
    ) {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(projection);

        DefaultOriginalStateReader<TEntity>.ValidateProjection(projection);

        if (repository is IEfCoreOriginalStateRepository<TEntity> ef) {
            var (handled, result) = await TryReadAdmittedAsync(ef, entity, projection, ct, options);
            if (handled) {
                return result;
            }
        }

        return await DefaultOriginalStateReader<TEntity>.QueryRepositoryAsync(repository, entity, projection, ct, options);
    }

    internal static async ValueTask<(bool Handled, OriginalResult<TResult> Result)> TryReadAdmittedAsync<TResult>(
        IEfCoreOriginalStateRepository<TEntity> repository,
        TEntity                                 entity,
        Expression<Func<TEntity, TResult>>      projection,
        CancellationToken                       ct,
        QueryOptions                            options
    ) {
        if (repository.FindAdmission(entity) is not { } admitted) {
            return (false, default);
        }

        var keys = DefaultOriginalStateReader<TEntity>.KeyPredicate(entity);
        return (true, await repository.ReadAdmittedAsync(admitted, keys, projection, options, ct));
    }
}
