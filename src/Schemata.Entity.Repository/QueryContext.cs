using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using Schemata.Entity.Repository.Advisors;

namespace Schemata.Entity.Repository;

/// <summary>
///     Carries the repository, constructed queryable, and result through the query and result
///     advisor pipelines (<see cref="IRepositoryQueryAdvisor{TEntity,TResult,T}" /> and
///     <see cref="IRepositoryResultAdvisor{TEntity, TResult, T}" />).
/// </summary>
/// <typeparam name="TEntity">The root entity type being queried.</typeparam>
/// <typeparam name="TResult">The projected result type of the query.</typeparam>
/// <typeparam name="T">
///     The scalar or aggregate return type (e.g., <see cref="bool" />, <see cref="int" />).
/// </typeparam>
public class QueryContext<TEntity, TResult, T> : IDisposable
    where TEntity : class
{
    private Action<QueryContext<TEntity, TResult, T>>? _onCompleted;

    /// <summary>Registers cleanup for advisor state at the end of this query, regardless of its outcome.</summary>
    public void OnCompleted(Action<QueryContext<TEntity, TResult, T>> cleanup) => _onCompleted += cleanup;

    /// <summary>Runs registered cleanup in registration order, even if a callback fails.</summary>
    /// <exception cref="AggregateException">More than one cleanup callback failed.</exception>
    public void Dispose() {
        try {
            Complete(null);
        } finally {
            GC.SuppressFinalize(this);
        }
    }

    internal void Complete(Exception? queryFailure) {
        var cleanup = _onCompleted;
        _onCompleted = null;
        if (cleanup is null) {
            return;
        }

        var failure = queryFailure;
        List<Exception>? failures = null;
        var callbacks = Delegate.EnumerateInvocationList(cleanup);
        foreach (Action<QueryContext<TEntity, TResult, T>> callback in callbacks) {
            try {
                callback(this);
            } catch (Exception error) {
                if (failure is null) {
                    failure = error;
                } else {
                    (failures ??= [failure]).Add(error);
                }
            }
        }

        if (failures is not null) {
            throw new AggregateException(failures);
        }

        if (queryFailure is null && failure is not null) {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>
    ///     Initializes a context for executing the given queryable.
    /// </summary>
    /// <param name="repository">The repository that initiated this query.</param>
    /// <param name="operation">The terminal operation the repository will apply to the query.</param>
    /// <param name="query">
    ///     The queryable after all build-query advisors and the user predicate have been applied.
    /// </param>
    /// <param name="options">Per-call query behavior overrides.</param>
    public QueryContext(
        IRepository<TEntity> repository,
        QueryOperation       operation,
        IQueryable<TResult>  query,
        QueryOptions         options = default
    ) {
        Repository = repository;
        Operation  = operation;
        Query      = query;
        Options    = options;
    }

    /// <summary>
    ///     The repository that initiated this query.
    /// </summary>
    public IRepository<TEntity> Repository { get; private set; }

    /// <summary>
    ///     The terminal operation the repository will apply to <see cref="Query" />.
    /// </summary>
    public QueryOperation Operation { get; }

    /// <summary>
    ///     The per-call query behavior overrides.
    /// </summary>
    public QueryOptions Options { get; }

    /// <summary>
    ///     Indicates an active implicit or explicitly joined unit of work, including enlistments with no local writes.
    /// </summary>
    public bool HasOpenWriteUnitOfWork => Repository is RepositoryBase<TEntity> repository && repository.HasOpenWriteUnitOfWork;

    /// <summary>
    ///     The queryable ready for execution.
    /// </summary>
    public IQueryable<TResult> Query { get; private set; }

    /// <summary>Prepares the pending query for materializing a result shared outside the repository.</summary>
    public void PrepareCacheFill() {
        if (Repository is RepositoryBase<TEntity> repository) {
            Query = repository.PrepareCacheFill(Query);
        }
    }

    /// <summary>
    ///     The result produced by executing <see cref="Query" />, or set by a query advisor that
    ///     short-circuits execution. Initialized to <see langword="default" />.
    /// </summary>
    public T? Result { get; set; }
}
