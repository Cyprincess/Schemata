using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Common;
using Schemata.Entity.Repository.Conversions;

namespace Schemata.Entity.Repository;

/// <summary>
///     Reads the original persisted or staged scalar projection of an entity without coupling the
///     core <see cref="IRepository{TEntity}" /> contract to provider change-tracking overhead.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public interface IOriginalStateReader<TEntity>
    where TEntity : class
{
    /// <summary>
    ///     Selects a direct mapped scalar property by primary key through build-query advisors.
    /// </summary>
    ValueTask<OriginalResult<TResult>> ReadOriginalAsync<TResult>(
        IRepository<TEntity>               repository,
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct      = default,
        QueryOptions                       options = default
    );
}

/// <summary>
///     Selects mapped entity types whose staged original values a buffered repository must preserve.
/// </summary>
public interface IOriginalStateCapturePolicy
{
    /// <summary>Determines whether admission into the write buffer captures original values for a mapped type.</summary>
    bool ShouldCapture(Type entityType);
}

/// <summary>
///     Optional capability implemented by buffered repositories to resolve in-flight staged
///     originals before falling back to a persistence query.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public interface IOriginalStateSource<TEntity>
    where TEntity : class
{
    ValueTask<(bool Handled, OriginalResult<TResult> Result)> TryReadOriginalAsync<TResult>(
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct,
        QueryOptions                       options
    );
}

/// <summary>
///     Default <see cref="IOriginalStateReader{TEntity}" /> that delegates to an in-flight
///     <see cref="IOriginalStateSource{TEntity}" /> when available and otherwise queries the
///     repository directly.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public sealed class DefaultOriginalStateReader<TEntity> : IOriginalStateReader<TEntity>
    where TEntity : class
{
    public async ValueTask<OriginalResult<TResult>> ReadOriginalAsync<TResult>(
        IRepository<TEntity>               repository,
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct      = default,
        QueryOptions                       options = default
    ) {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(projection);

        ValidateProjection(projection);

        if (repository is IOriginalStateSource<TEntity> source) {
            var (handled, result) = await source.TryReadOriginalAsync(entity, projection, ct, options);
            if (handled) {
                return result;
            }
        }

        return await QueryRepositoryAsync(repository, entity, projection, ct, options);
    }

    public static ValueTask<OriginalResult<TResult>> QueryRepositoryAsync<TResult>(
        IRepository<TEntity>               repository,
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct      = default,
        QueryOptions                       options = default
    ) {
        var keys = KeyPredicate(entity);
        return repository.SingleOrDefaultAsync(
            q => q.Where(keys).Select(projection).Select(value => new OriginalResult<TResult>(true, value)),
            ct,
            options);
    }

    public static Expression<Func<TEntity, bool>> KeyPredicate(TEntity entity) {
        var properties = RepositoryBase.KeyPropertiesCache(typeof(TEntity));
        if (properties.Count == 0) {
            throw new ArgumentException(SchemataResources.GetResourceString(SchemataResources.TABLE_KEY_REQUIRED));
        }

        var parameter = Expression.Parameter(typeof(TEntity), "entity");
        var predicate = properties
            .Select<PropertyInfo, Expression>(property => Expression.Equal(
                Expression.Property(parameter, property),
                Expression.Constant(property.GetValue(entity), property.PropertyType)))
            .Aggregate(Expression.AndAlso);

        return Expression.Lambda<Func<TEntity, bool>>(predicate, parameter);
    }

    public static void ValidateProjection<TResult>(Expression<Func<TEntity, TResult>> projection) {
        if (projection.Body is not MemberExpression { Member: PropertyInfo property } member
         || member.Expression != projection.Parameters[0]
         || property.DeclaringType?.IsInterface != false
         || property.GetMethod is not { IsPublic: true, IsStatic: false }
         || property.SetMethod is null
         || property.GetIndexParameters().Length != 0
         || property.HasCustomAttribute<NotMappedAttribute>(false)
         || !JsonColumnTypes.IsScalar(Nullable.GetUnderlyingType(typeof(TResult)) ?? typeof(TResult))) {
            throw new ArgumentException("An original query requires a direct mapped scalar property projection.", nameof(projection));
        }
    }
}
