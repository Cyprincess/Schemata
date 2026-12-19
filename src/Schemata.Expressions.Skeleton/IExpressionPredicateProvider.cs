#nullable enable
using System;
using System.Linq.Expressions;

namespace Schemata.Expressions.Skeleton;

/// <summary>Admits predicates whose selection is preserved by a repository's native query.</summary>
public interface IExpressionPredicateProvider<TEntity>
{
    /// <summary>Checks translation of the predicate without reading rows. Omit the projection for an entity predicate.</summary>
    bool CanPush<T>(Expression<Func<T, bool>> predicate, Expression<Func<TEntity, T>>? projection = null);
}
