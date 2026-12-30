#nullable enable
using System;
using System.Linq.Expressions;

namespace Schemata.Entity.Repository;

/// <summary>Optional capability for preserving CLR predicate selection in native queries.</summary>
public interface IExpressionPredicateProvider<TEntity>
{
    /// <summary>Returns the predicate to execute, or null if native translation and equivalent selection cannot be established without reading rows.</summary>
    /// <remarks>Omit the projection only when <typeparamref name="T" /> is <typeparamref name="TEntity" />.</remarks>
    Expression<Func<T, bool>>? Prepare<T>(Expression<Func<T, bool>> predicate, Expression<Func<TEntity, T>>? projection = null);

    /// <summary>Prepares an ordinal string membership predicate for a directly mapped JSON collection.</summary>
    /// <returns>A native predicate, or null when equivalent selection cannot be established.</returns>
    Expression<Func<TEntity, bool>>? PrepareCollectionMember(Expression<Func<TEntity, object?>> collection, string value) => null;
}
