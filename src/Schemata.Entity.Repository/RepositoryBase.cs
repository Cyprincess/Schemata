using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Entity.Repository.Advisors;

namespace Schemata.Entity.Repository;

/// <summary>
///     Non-generic base class providing shared key-property caching logic for repository
///     implementations.
/// </summary>
public abstract class RepositoryBase
{
    private static readonly ConcurrentDictionary<RuntimeTypeHandle, IReadOnlyList<PropertyInfo>> KeyProperties = new();

    /// <summary>
    ///     Resolves the key properties for the specified type by reading the class-level
    ///     <see cref="PrimaryKeyAttribute" />, then falling back to the
    ///     <see cref="IIdentifier.Uid" /> convention when no attribute is declared.
    /// </summary>
    /// <param name="type">The entity type to inspect.</param>
    /// <returns>The list of key property infos.</returns>
    public static IReadOnlyList<PropertyInfo> ResolveKeyProperties(Type type) {
        var properties = TypePropertiesCache(type);

        var primary = type.GetCustomAttribute<PrimaryKeyAttribute>(true);
        if (primary is not null) {
            var map      = properties.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var resolved = new List<PropertyInfo>();
        foreach (var name in primary.Properties) {
                if (map.TryGetValue(name, out var prop)) {
                    resolved.Add(prop);
                } else {
                    resolved.Clear();
                    break;
                }
            }

            if (resolved.Count > 0) {
                return resolved;
            }
        }

        var id = properties.FirstOrDefault(p => string.Equals(p.Name, nameof(IIdentifier.Uid), StringComparison.InvariantCultureIgnoreCase));
        if (id is not null) {
            return new List<PropertyInfo> { id };
        }

        return new List<PropertyInfo>();
    }

    /// <summary>
    ///     Returns the cached list of key properties for the specified type.
    /// </summary>
    /// <param name="type">The entity type to inspect.</param>
    /// <returns>The list of key property infos.</returns>
    public static IReadOnlyList<PropertyInfo> KeyPropertiesCache(Type type) {
        if (KeyProperties.TryGetValue(type.TypeHandle, out var properties)) {
            return properties;
        }

        properties = ResolveKeyProperties(type);

        KeyProperties[type.TypeHandle] = properties;

        return properties;
    }

    /// <summary>
    ///     Returns mapped properties for the specified entity type.
    /// </summary>
    /// <param name="type">The entity type to inspect.</param>
    /// <returns>The mapped property infos.</returns>
    protected static IReadOnlyList<PropertyInfo> TypePropertiesCache(Type type) {
        var properties = AppDomainTypeCache.GetProperties(type).Values.Where(IsMapped).ToList();
        return properties;
    }

    private static bool IsMapped(PropertyInfo property) {
        if (!property.CanRead) {
            return false;
        }

        var getter = property.GetGetMethod();
        if (getter is null) {
            return false;
        }

        return !property.HasCustomAttribute<NotMappedAttribute>(false);
    }
}

/// <summary>
///     Abstract base class for repository implementations providing advisor pipeline
///     integration and common CRUD logic. All query methods pass through
///     <see cref="IRepositoryBuildQueryAdvisor{TEntity}" />; mutate methods delegate
///     to abstract/virtual methods that concrete providers must implement.
/// </summary>
/// <typeparam name="TEntity">The entity type managed by this repository.</typeparam>
public abstract class RepositoryBase<TEntity> : RepositoryBase, IRepository<TEntity>, IRepositoryQueryRoot<TEntity>
    where TEntity : class
{
    /// <summary>
    ///     <see langword="true" /> when <typeparamref name="TEntity" /> is <see cref="IConcurrency" />
    ///     and its <see cref="IConcurrency.Timestamp" /> carries <see cref="ConcurrencyCheckAttribute" />,
    ///     enabling provider-level optimistic concurrency on update. Consumers opt in by annotating
    ///     the concrete entity property; the attribute on the interface alone does not propagate.
    /// </summary>
    protected static readonly bool IsConcurrencyControlled = typeof(IConcurrency).IsAssignableFrom(typeof(TEntity))
                                                          && AppDomainTypeCache.GetProperty(typeof(TEntity), nameof(IConcurrency.Timestamp))?.GetCustomAttribute<ConcurrencyCheckAttribute>(true) is not null;

    // Instance-level monotonic write sequence; advances only after the provider successfully stages
    // or executes a write. _enlistmentStart re-baselines at every enlistment so a per-call delta
    // yields the MutationResult and the join guard reads a scalar fact instead of entity lists.
    private long _writeSequence;
    private long _enlistmentStart;

    private bool _completed;
    private bool _disposed;

    // The scope of the current enlistment; its sinks read the cache-eviction request when that one
    // enlistment completes, so a request never reaches a later commit.
    private CommitScope? _commitScope;

    private IUnitOfWork? _uow;
    private IUnitOfWork? _writeUnitOfWork;

    /// <summary>
    ///     Initializes repository base state with the service provider and a new advice context.
    /// </summary>
    /// <param name="sp">The service provider associated with this repository instance.</param>
    protected RepositoryBase(IServiceProvider sp) {
        ServiceProvider = sp;
        AdviceContext   = new(sp);
    }

    /// <summary>
    ///     The service provider associated with this repository instance.
    /// </summary>
    protected virtual IServiceProvider ServiceProvider { get; }

    /// <summary><see langword="true" /> when the repository owns its context's lifetime.</summary>
    protected bool OwnsContext { get; set; } = true;

    /// <summary><see langword="true" /> after the repository has been disposed.</summary>
    protected bool IsDisposed => _disposed;

    #region IRepository<TEntity> Members

    public virtual AdviceContext AdviceContext { get; }

    Task<IQueryable<TEntity>> IRepositoryQueryRoot<TEntity>.GetQueryRootAsync(CancellationToken ct) =>
        BuildQueryAsync<TEntity>(query => query, ct);

    internal bool HasOpenWriteUnitOfWork => !_disposed && !_completed && _writeUnitOfWork is not null;

    public virtual async IAsyncEnumerable<TResult> ListAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        [EnumeratorCancellation] CancellationToken      ct      = default,
        QueryOptions                                    options = default
    ) {
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        var query = await BuildQueryAsync(predicate, ct, options);

        var enumerable = AsAsyncEnumerable(query, ct);

        await foreach (var entity in enumerable) {
            ct.ThrowIfCancellationRequested();
            yield return entity;
        }
    }

    public virtual ValueTask<TEntity?> GetAsync(TEntity? entity, CancellationToken ct = default, QueryOptions options = default) {
        return GetAsync<TEntity>(entity, ct, options);
    }

    public virtual ValueTask<TResult?> GetAsync<TResult>(TEntity? entity, CancellationToken ct = default, QueryOptions options = default) {
        if (entity is null) {
            return ValueTask.FromResult(default(TResult));
        }

        var type = entity.GetType();

        var properties = KeyPropertiesCache(type);
        if (properties.Count == 0) {
            throw new ArgumentException(SchemataResources.GetResourceString(SchemataResources.TABLE_KEY_REQUIRED));
        }

        var keys = new List<object>();
        foreach (var property in properties) {
            var value = property.GetValue(entity);
            if (value is null) {
                return ValueTask.FromResult(default(TResult));
            }

            keys.Add(value);
        }

        return FindAsync<TResult>([.. keys], ct, options);
    }

    public virtual ValueTask<TEntity?> FindAsync(object[] keys, CancellationToken ct = default, QueryOptions options = default) {
        return FindAsync<TEntity>(keys, ct, options);
    }

    public virtual async ValueTask<TResult?> FindAsync<TResult>(object[] keys, CancellationToken ct = default, QueryOptions options = default) {
        ct.ThrowIfCancellationRequested();

        var type = typeof(TEntity);

        var properties = KeyPropertiesCache(type);
        if (properties.Count == 0) {
            throw new ArgumentException(SchemataResources.GetResourceString(SchemataResources.TABLE_KEY_REQUIRED));
        }

        if (properties.Count != keys.Length) {
            throw new ArgumentException(SchemataResources.GetResourceString(SchemataResources.ENTITY_KEY_COUNT_MISMATCH));
        }

        var predicate = Predicate.True<TEntity>();

        var instance = Expression.Parameter(type, "e");

        for (var i = 0; i < properties.Count; i++) {
            var info     = properties[i];
            var property = Expression.Property(instance, info);
            var value    = Expression.Constant(keys[i], property.Type);
            var equality = Expression.Equal(property, value);

            var lambda = Expression.Lambda<Func<TEntity, bool>>(equality, instance);

            predicate = predicate.And(lambda);
        }

        return await SingleOrDefaultAsync<TResult>(q => q.Where(predicate).OfType<TResult>(), ct, options);
    }

    public virtual ValueTask<TResult?> FirstOrDefaultAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) => RunQueryAsync<TResult, TResult>(predicate, QueryOperation.FirstOrDefault,
        static (repository, query, token) => repository.FirstOrDefaultAsync(query, token), ct, options);

    public virtual ValueTask<TResult?> SingleOrDefaultAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) => RunQueryAsync<TResult, TResult>(predicate, QueryOperation.SingleOrDefault,
        static (repository, query, token) => repository.SingleOrDefaultAsync(query, token), ct, options);

    public virtual ValueTask<bool> AnyAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) => RunQueryAsync<TResult, bool>(predicate, QueryOperation.Any,
        static (repository, query, token) => repository.AnyAsync(query, token), ct, options);

    public virtual ValueTask<int> CountAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) => RunQueryAsync<TResult, int>(predicate, QueryOperation.Count,
        static (repository, query, token) => repository.CountAsync(query, token), ct, options);

    public virtual ValueTask<long> LongCountAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) => RunQueryAsync<TResult, long>(predicate, QueryOperation.LongCount,
        static (repository, query, token) => repository.LongCountAsync(query, token), ct, options);

    private async ValueTask<T?> RunQueryAsync<TResult, T>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>?                 predicate,
        QueryOperation                                                  operation,
        Func<RepositoryBase<TEntity>, IQueryable<TResult>, CancellationToken, Task<T?>> execute,
        CancellationToken                                               ct,
        QueryOptions                                                    options
    ) {
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        var query   = await BuildQueryAsync(predicate, ct, options);
        var context = new QueryContext<TEntity, TResult, T>(this, operation, query, options);

        Exception? failure = null;
        try {
            switch (await Advisor.For<IRepositoryQueryAdvisor<TEntity, TResult, T>>()
                                 .RunAsync(AdviceContext, context, ct)) {
                case AdviseResult.Block:
                    return default;
                case AdviseResult.Handle:
                    return context.Result;
            }

            context.Result = await execute(this, context.Query, ct);

            var advice = await Advisor.For<IRepositoryResultAdvisor<TEntity, TResult, T>>()
                                      .RunAsync(AdviceContext, context, ct);
            return advice == AdviseResult.Block ? default : context.Result;
        } catch (Exception error) {
            failure = error;
            throw;
        } finally {
            context.Complete(failure);
        }
    }

    public virtual ValueTask<long?> EstimateCountAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) {
        ct.ThrowIfCancellationRequested();
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        return ValueTask.FromResult<long?>(null);
    }

    public abstract Task<MutationResult> AddAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);

    public virtual async Task AddRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default) {
        foreach (var entity in entities) {
            ct.ThrowIfCancellationRequested();
            await AddAsync(entity, ct, options);
        }
    }

    public abstract Task<MutationResult> UpdateAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);

    public abstract Task<MutationResult> RemoveAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default);

    public virtual async Task RemoveRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default) {
        foreach (var entity in entities) {
            ct.ThrowIfCancellationRequested();
            await RemoveAsync(entity, ct, options);
        }
    }

    public virtual async Task CommitAsync(CancellationToken ct = default) {
        if (_completed) {
            throw new InvalidOperationException("Repository's unit of work has already completed. Resolve a fresh IRepository<T> to start new work.");
        }

        if (_uow is not null) {
            await _uow.CommitAsync(ct);
            Reopen();
            return;
        }

        if (!OwnsContext) {
            throw new InvalidOperationException("Repository is enlisted in a unit of work. Call IUnitOfWork.CommitAsync instead.");
        }

        // Owned but never mutated: a degenerate commit sends no committed notification.
        Reopen();
    }

    public virtual IUnitOfWork Begin(IsolationLevel? isolationLevel = null) {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var uow = CreateUnitOfWork(isolationLevel);
        try {
            Join(uow);
            return uow;
        } catch {
            uow.Dispose();
            throw;
        }
    }

    public virtual void Join(IUnitOfWork uow) {
        ArgumentNullException.ThrowIfNull(uow);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ReferenceEquals(_writeUnitOfWork, uow) && !_completed) return;
        if (!OwnsContext) {
            throw new InvalidOperationException("Repository is already enlisted in a unit of work.");
        }

        if (_writeSequence != _enlistmentStart) {
            throw new InvalidOperationException("Cannot enlist a repository with uncommitted work. "
                                              + "Call CommitAsync before Join, or resolve a fresh IRepository<T> instance.");
        }

        Enlist(uow);
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        // Dispose the implicit unit of work (rolling back when it was never committed); fall back to
        // the owned read context when no mutation enlisted one. An externally joined unit of work is
        // the caller's to dispose, so do nothing in that case.
        if (_uow is not null) {
            _uow.Dispose();
        } else if (OwnsContext) {
            DisposeContext();
        }

        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync() {
        if (_disposed) return;
        _disposed = true;

        if (_uow is not null) {
            await _uow.DisposeAsync();
        } else if (OwnsContext) {
            await DisposeContextAsync();
        }

        GC.SuppressFinalize(this);
    }

    #endregion

    /// <summary>
    ///     Converts a provider queryable into an async enumerable.
    /// </summary>
    /// <typeparam name="TResult">The query result element type.</typeparam>
    /// <param name="query">The provider queryable to enumerate.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A cancellable async enumerable over the query results.</returns>
    protected abstract ConfiguredCancelableAsyncEnumerable<TResult> AsAsyncEnumerable<TResult>(
        IQueryable<TResult> query,
        CancellationToken   ct
    );

    /// <summary>
    ///     Executes a provider query and returns its first result or <see langword="null" />.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The first result or <see langword="null" />.</returns>
    protected abstract Task<TResult?> FirstOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct);

    /// <summary>
    ///     Executes a provider query and returns its single result or <see langword="null" />.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The single result or <see langword="null" />.</returns>
    protected abstract Task<TResult?> SingleOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct);

    /// <summary>
    ///     Executes a provider query and returns whether it contains any results.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns><see langword="true" /> when the query contains at least one result.</returns>
    protected abstract Task<bool> AnyAsync<TResult>(IQueryable<TResult> query, CancellationToken ct);

    /// <summary>
    ///     Executes a provider query and returns the result count.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The result count.</returns>
    protected abstract Task<int> CountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct);

    /// <summary>
    ///     Executes a provider query and returns the result count as a 64-bit integer.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The result count.</returns>
    protected abstract Task<long> LongCountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct);

    /// <summary>
    ///     The instance-level monotonic write sequence. Providers compare it around a call to
    ///     produce the per-call <see cref="MutationResult" />.
    /// </summary>
    protected long WriteSequence => _writeSequence;

    /// <summary>
    ///     Records a successfully staged or executed provider write: advances the write sequence. The
    ///     per-enlistment commit sink registered by <see cref="Join" />/<c>EnsureWriteUnitOfWork</c>
    ///     reads the sequence delta to decide whether the type-level committed notification runs.
    /// </summary>
    protected void StageWrite() { _writeSequence++; }

    /// <summary>
    ///     Resolves the per-call result from the write-sequence delta since <paramref name="mark" />.
    ///     A no-write <see cref="AdviseResult.Handle" /> yields <see cref="MutationResult.NoWrite" />;
    ///     a handled operation whose advisors staged a nested write on this repository (e.g.
    ///     soft-delete) yields <see cref="MutationResult.Applied" />; blocking after a staged write
    ///     is a contract violation and throws.
    /// </summary>
    protected MutationResult ResolveWriteResult(long mark, AdviseResult result) {
        if (_writeSequence == mark) {
            return MutationResult.NoWrite;
        }

        if (result == AdviseResult.Block) {
            throw new InvalidOperationException("An advisor blocked the write after staging changes. Return AdviseResult.Handle for writes that intentionally replace staging.");
        }

        return MutationResult.Applied;
    }

    /// <summary>
    ///     Completes the repository's enlistment after the unit of work commits. The type-level
    ///     <see cref="IRepositoryCommittedAdvisor{TEntity}" /> pipeline runs only when this
    ///     enlistment staged at least one write; a pure-read or fully handled enlistment completes
    ///     without notifying.
    /// </summary>
    private async Task DispatchCommittedAsync(CommitScope scope, CancellationToken ct) {
        _completed = true;

        var ignoreCacheEviction = scope.IgnoreCacheEviction;
        scope.IgnoreCacheEviction = false;
        if (ReferenceEquals(_commitScope, scope)) {
            _commitScope = null;
        }

        if (_writeSequence == _enlistmentStart) {
            return;
        }

        await Advisor.For<IRepositoryCommittedAdvisor<TEntity>>()
                     .RunAsync(AdviceContext, this, new MutationOptions(IgnoreCacheEviction: ignoreCacheEviction), ct);
    }

    /// <summary>
    ///     Ensures the repository writes through a unit of work before its first standalone
    ///     mutation. When the repository still owns its context, this enlists a fresh
    ///     repository-owned unit of work (created by <see cref="CreateUnitOfWork" />); once the
    ///     repository is enlisted (here or via <see cref="Join" />) it is a no-op.
    /// </summary>
    protected void EnsureWriteUnitOfWork() {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed) {
            throw new InvalidOperationException("Repository's unit of work has already completed. Resolve a fresh IRepository<T> to start new work.");
        }

        if (!OwnsContext) {
            return;
        }

        var uow = CreateUnitOfWork(null);
        try {
            Enlist(uow);
            _uow = uow;
        } catch {
            uow.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Reopens the repository after its own unit of work commits. The context adopted from that
    ///     unit of work stays in place until the next write enlists a fresh one, so reads between the
    ///     two still resolve; after the implicit commit the repository owns the live context for reads,
    ///     and the next write replaces it with a fresh unit-of-work context.
    /// </summary>
    private void Reopen() {
        _uow             = null;
        _writeUnitOfWork = null;
        _enlistmentStart = _writeSequence;
        _completed       = false;
        _commitScope     = null;
        OwnsContext      = true;
    }

    private void Enlist(IUnitOfWork uow) {
        AttachContext(uow);
        _writeUnitOfWork = uow;
        _enlistmentStart = _writeSequence;

        // One scope per enlistment: the sinks registered below read the request this enlistment
        // collected, and clearing it on completion keeps a later commit unaffected.
        var scope = new CommitScope();
        _commitScope = scope;

        // Enlistment completion is registered independently of any staged write: a pure-read or
        // fully handled enlistment must still observe the outer commit and complete, while the
        // type-level notification stays gated on the write-sequence delta inside the sink.
        uow.AddCommitSink(CommitOrders.Repository, ct => DispatchCommittedAsync(scope, ct));
        uow.AddRollbackSink(() => {
            _completed = true;
            scope.IgnoreCacheEviction = false;
            if (ReferenceEquals(_commitScope, scope)) {
                _commitScope = null;
            }
        });

        OwnsContext = false;
    }

    /// <summary>
    ///     Runs the <see cref="IRepositoryAddAdvisor{TEntity}" /> chain for a single entity and
    ///     returns its advise result, so callers skip persistence unless the chain continues.
    /// </summary>
    protected async Task<AdviseResult> RunAddAdvisorsAsync(TEntity entity, MutationOptions options, CancellationToken ct) {
        return await Advisor.For<IRepositoryAddAdvisor<TEntity>>()
                            .RunAsync(AdviceContext, this, entity, options, ct);
    }

    /// <summary>
    ///     Returns the provider query root for <typeparamref name="TEntity" />.
    /// </summary>
    /// <returns>The provider queryable for the entity set.</returns>
    protected abstract IQueryable<TEntity> AsQueryable();

    /// <summary>
    ///     Records the caller's cache-eviction suppression on the current enlistment. A read
    ///     contributes to work already in progress; a write tracks after enlisting, so its request
    ///     reaches the unit of work that write opens. With no enlistment there is no commit to
    ///     suppress.
    /// </summary>
    /// <param name="ignore">Whether the operation requested eviction suppression.</param>
    protected void TrackEvictionSuppression(bool ignore) {
        if (ignore) {
            _commitScope?.IgnoreCacheEviction = true;
        }
    }

    /// <summary>
    ///     Creates the provider's unit of work for this repository's context. Used by
    ///     <see cref="Begin" /> and by <see cref="EnsureWriteUnitOfWork" /> to back standalone
    ///     writes.
    /// </summary>
    protected abstract IUnitOfWork CreateUnitOfWork(IsolationLevel? isolationLevel);

    /// <summary>
    ///     Replaces the repository's owned context with the unit of work's context. The base wires
    ///     the commit and rollback sinks and sets <see cref="OwnsContext" /> to
    ///     <see langword="false" /> after this call returns.
    /// </summary>
    protected abstract void AttachContext(IUnitOfWork uow);

    /// <summary>
    ///     Builds a provider queryable after applying build-query advisors and the optional projection.
    /// </summary>
    /// <remarks>
    ///     The pipeline is provider-neutral: it assembles the query root through the overridable
    ///     <see cref="AsQueryContainer" /> / <see cref="BuildQuery{TResult}" /> seams and never
    ///     touches a provider API directly, so it lives here rather than in each adapter.
    /// </remarks>
    /// <typeparam name="TResult">The projected result type.</typeparam>
    /// <param name="predicate">An optional query transformation.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="options">Per-call query behavior overrides.</param>
    /// <returns>The built queryable.</returns>
    protected async Task<IQueryable<TResult>> BuildQueryAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken                               ct,
        QueryOptions                                    options = default
    ) {
        return await BuildQueryAsync(null, predicate, ct, options);
    }

    protected async Task<IQueryable<TResult>> BuildQueryAsync<TResult>(
        QueryContainer<TEntity>? container,
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken ct,
        QueryOptions options = default
    ) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed) {
            throw new InvalidOperationException("Repository's unit of work has already completed. Resolve a fresh IRepository<T> to start new work.");
        }

        container ??= AsQueryContainer(options);

        switch (await Advisor.For<IRepositoryBuildQueryAdvisor<TEntity>>()
                             .RunAsync(AdviceContext, container, ct)) {
            case AdviseResult.Continue:
            case AdviseResult.Handle:
            default:
                break;
            case AdviseResult.Block:
                container.ApplyModification(q => q.Where(_ => false));
                break;
        }

        return BuildQuery(container.Query, predicate);
    }

    /// <summary>
    ///     Prepares a query for shared caching without reusing instances from an earlier materialization.
    /// </summary>
    protected internal virtual IQueryable<TResult> PrepareCacheFill<TResult>(IQueryable<TResult> query) => query;

    /// <summary>
    ///     Creates a query container from the provider query root.
    /// </summary>
    /// <param name="options">Per-call query behavior overrides.</param>
    /// <returns>A query container for the current repository.</returns>
    protected virtual QueryContainer<TEntity> AsQueryContainer(QueryOptions options) {
        var query = AsQueryable();

        var container = new QueryContainer<TEntity>(this, query, options);

        return container;
    }

    /// <summary>
    ///     Applies the optional projection to a queryable or casts it to the requested result type.
    /// </summary>
    /// <typeparam name="TResult">The projected result type.</typeparam>
    /// <param name="query">The source entity queryable.</param>
    /// <param name="predicate">An optional query transformation.</param>
    /// <returns>The projected queryable.</returns>
    protected virtual IQueryable<TResult> BuildQuery<TResult>(
        IQueryable<TEntity>                             query,
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate
    ) {
        if (predicate is not null) {
            return predicate(query);
        }

        return query.OfType<TResult>();
    }

    /// <summary>
    ///     Disposes the provider context owned by this repository.
    /// </summary>
    protected abstract void DisposeContext();

    /// <summary>
    ///     Asynchronously disposes the provider context owned by this repository.
    /// </summary>
    /// <returns>A value task that completes when disposal finishes.</returns>
    protected virtual ValueTask DisposeContextAsync() {
        DisposeContext();
        return ValueTask.CompletedTask;
    }

    #region Nested type: CommitScope

    /// <summary>
    ///     Carries the cache-eviction request of exactly one enlistment from the operations inside
    ///     that enlistment to its commit and rollback sinks.
    /// </summary>
    private sealed class CommitScope
    {
        public bool IgnoreCacheEviction { get; set; }
    }

    #endregion
}
