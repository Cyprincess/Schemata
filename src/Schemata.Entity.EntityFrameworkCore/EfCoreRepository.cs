using System;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Advice;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Skeleton;

namespace Schemata.Entity.EntityFrameworkCore;

/// <summary>
///     Entity Framework Core implementation of <see cref="RepositoryBase{TEntity}" />.
/// </summary>
/// <typeparam name="TContext">The <see cref="DbContext" /> type.</typeparam>
/// <typeparam name="TEntity">The entity type managed by this repository.</typeparam>
public class EfCoreRepository<TContext, TEntity>
    : RepositoryBase<TEntity>, IQueryCacheKeyProvider, IRepositorySource,
      IEfCoreOriginalStateRepository<TEntity>, IOriginalStateSource<TEntity>, IExpressionPredicateProvider<TEntity>
    where TContext : DbContext
    where TEntity : class
{
    private readonly IDbContextFactory<TContext>        _factory;
    private readonly RepositoryBinding                  _binding;
    private readonly string?                            _factoryIdentity;
    private readonly IOriginalStateCapturePolicy?        _originals;

    private TContext?                   _context;
    private EfCoreUnitOfWork<TContext>? _unitOfWork;
    private EfCoreOriginalTracker?      _ownedTracker;

    /// <summary>
    ///     Initializes a new instance of the <see cref="EfCoreRepository{TContext,TEntity}" /> class.
    /// </summary>
    /// <param name="sp">The service provider.</param>
    /// <param name="factory">The factory that creates a dedicated EF Core database context.</param>
    public EfCoreRepository(IServiceProvider sp, IDbContextFactory<TContext> factory) : base(sp) {
        _factory              = factory;
        _binding              = sp.GetService<RepositoryBinding>() ?? RepositoryBinding.Default;
        _factoryIdentity      = factory is IRepositorySourceIdentity identity ? identity.TryGetIdentity(_binding) : null;
        _originals            = sp.GetService<IOriginalStateCapturePolicy>();
    }

    /// <summary>
    ///     The active EF Core context used by repository operations.
    /// </summary>
    protected virtual TContext Context
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _context ??= CreateOwnedContext();
        }
    }

    /// <summary>
    ///     The EF Core set for <typeparamref name="TEntity" /> on the active context.
    /// </summary>
    protected virtual DbSet<TEntity> DbSet => Context.Set<TEntity>();

    private TContext CreateOwnedContext() {
        var context = _factory.CreateDbContext();
        if (_originals is null) {
            return context;
        }

        try {
            _ownedTracker = new(context, _originals);
            return context;
        } catch {
            context.Dispose();
            throw;
        }
    }

    protected override IQueryable<TEntity> AsQueryable() { return DbSet.AsQueryable(); }

    bool IExpressionPredicateProvider<TEntity>.CanPush<T>(
        Expression<Func<T, bool>> predicate, Expression<Func<TEntity, T>>? projection
    ) {
        if (!RelationalPredicate.IsSafe(predicate, projection, IsMapped)) return false;

        var source = AsQueryable();
        var query = (projection is null ? (IQueryable<T>)source : source.Select(projection)).Where(predicate);
        try {
            using var command = query.CreateDbCommand();
            return true;
        } catch (InvalidOperationException ex) when (ex.TargetSite?.DeclaringType == typeof(QueryableMethodTranslatingExpressionVisitor)) {
            return false;
        }

        bool IsMapped(MemberInfo member) =>
            Context.Model.FindEntityType(typeof(TEntity))?.FindProperty(member.Name) is { } property
            && (property.PropertyInfo == member || property.FieldInfo == member)
            && property.GetTypeMapping().Converter is null;
    }

    /// <inheritdoc />
    protected override IQueryable<TResult> PrepareCacheFill<TResult>(IQueryable<TResult> query) {
        // The outer projection lets EF apply no-tracking even when TResult is a value type.
        return query.Select(result => new { Result = result }).AsNoTracking().Select(row => row.Result);
    }

    public override async Task<MutationResult> AddAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var mark   = WriteSequence;
        var advise = await RunAddAdvisorsAsync(entity, options, ct);
        if (advise != AdviseResult.Continue) {
            return ResolveWriteResult(mark, advise);
        }

        EnsureWriteUnitOfWork();
        TrackEvictionSuppression(options.IgnoreCacheEviction);

        await Context.AddAsync(entity, ct);

        StageWrite();

        return MutationResult.Applied;
    }

    public override async Task<MutationResult> UpdateAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var mark = WriteSequence;

        var advise = await Advisor.For<IRepositoryUpdateAdvisor<TEntity>>()
                                  .RunAsync(AdviceContext, this, entity, options, ct);
        if (advise != AdviseResult.Continue) {
            return ResolveWriteResult(mark, advise);
        }

        EnsureWriteUnitOfWork();
        TrackEvictionSuppression(options.IgnoreCacheEviction);

        var entry = Context.Entry(entity);

        if (entry.State == EntityState.Added) {
            StageWrite();

            return MutationResult.Applied;
        }

        // The caller's stamp predicates the commit; the unit of work rotates it at save time.
        // Detached instances attach with the caller values (the stamp becomes the original value);
        // tracked instances keep their tracker state — only the concurrency baseline is re-read from
        // the caller — and are forced to a full update so a touch still writes.
        if (entry.State == EntityState.Detached) {
            Context.Update(entity);
        } else {
            if (IsConcurrencyControlled) {
                entry.Property(nameof(IConcurrency.Timestamp)).OriginalValue = ((IConcurrency)entity).Timestamp;
            }

            entry.State = EntityState.Modified;
        }

        StageWrite();

        return MutationResult.Applied;
    }

    public override async Task<MutationResult> RemoveAsync(TEntity entity, CancellationToken ct = default, MutationOptions options = default) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var mark = WriteSequence;

        var advise = await Advisor.For<IRepositoryRemoveAdvisor<TEntity>>()
                                  .RunAsync(AdviceContext, this, entity, options, ct);
        if (advise != AdviseResult.Continue) {
            return ResolveWriteResult(mark, advise);
        }

        EnsureWriteUnitOfWork();
        TrackEvictionSuppression(options.IgnoreCacheEviction);

        Context.Remove(entity);

        StageWrite();

        return MutationResult.Applied;
    }

    protected override ConfiguredCancelableAsyncEnumerable<TResult> AsAsyncEnumerable<TResult>(
        IQueryable<TResult> query,
        CancellationToken   ct
    ) {
        return query.AsAsyncEnumerable().WithCancellation(ct);
    }

    protected override Task<TResult?> FirstOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct)
        where TResult : default {
        return query.FirstOrDefaultAsync(ct);
    }

    protected override Task<TResult?> SingleOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct)
        where TResult : default {
        return query.SingleOrDefaultAsync(ct);
    }

    protected override Task<bool> AnyAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) {
        return query.AnyAsync(ct);
    }

    protected override Task<int> CountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) {
        return query.CountAsync(ct);
    }

    protected override Task<long> LongCountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) {
        return query.LongCountAsync(ct);
    }

    public override async ValueTask<long?> EstimateCountAsync<TResult>(
        Func<IQueryable<TEntity>, IQueryable<TResult>>? predicate,
        CancellationToken ct = default,
        QueryOptions options = default
    ) {
        ct.ThrowIfCancellationRequested();
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        var estimator = ServiceProvider.GetService<IEfCoreCountEstimator<TContext>>();
        if (estimator is null) {
            return null;
        }

        var query = await BuildQueryAsync(predicate, ct, options);
        return await estimator.EstimateAsync(Context, query, ct);
    }

    /// <summary>
    ///     Builds a stable cache key for the query's translated SQL. Returns
    ///     <see langword="null" /> for non-relational providers and SQLite in-memory
    ///     connections, whose identity cannot distinguish databases.
    /// </summary>
    /// <param name="query">The translated query.</param>
    /// <typeparam name="TResult">The query result element type.</typeparam>
    /// <returns>The hashed cache key, or <see langword="null" /> when caching must be disabled.</returns>
    public string? GetQueryCacheKey<TResult>(IQueryable<TResult> query) {
        if (Context.Database.IsRelational() is false || Context.Database.ProviderName is not { } provider) {
            return null;
        }

        var connection = Context.Database.GetDbConnection();
        if (EfCoreSourceKeys.IsEphemeralDataSource(connection)) {
            return null;
        }

        using var command = query.CreateDbCommand();

        return QueryCacheKey.Create(
            provider,
            EfCoreSourceKeys.DescribeSource(connection),
            command.CommandText,
            command.Parameters.Cast<DbParameter>().Select(p => (p.ParameterName, DescribeDbType(p), (object?)p.Value)));
    }

    /// <inheritdoc />
    public string SourceKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return EfCoreSourceKeys.CreateKey(Context, _factory, _binding);
        }
    }

    private static string DescribeDbType(DbParameter parameter) {
        var type = parameter.DbType.ToString();
        if (parameter.Size > 0) {
            type += $"({parameter.Size})";
        } else if (parameter.Precision > 0 || parameter.Scale > 0) {
            type += $"({parameter.Precision},{parameter.Scale})";
        }

        return type;
    }

    protected override IUnitOfWork CreateUnitOfWork(IsolationLevel? isolationLevel) {
        return new EfCoreUnitOfWork<TContext>(_factory, ServiceProvider, isolationLevel);
    }

    protected override void AttachContext(IUnitOfWork uow) {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (uow is not EfCoreUnitOfWork<TContext> ef) {
            throw new InvalidOperationException($"UoW of type {
                uow.GetType()
            } is not compatible with repository expecting {
                typeof(TContext)
            }.");
        }

        if (_context is null && ReferenceEquals(ef.Factory, _factory)) {
            if (ef.Binding != _binding) {
                throw new InvalidOperationException(
                    $"Cannot join a unit of work bound to a different source or tenant binding; repository context type {typeof(TContext)}.");
            }

            _context = ef.Context;
        } else if (_context is null
                && _factoryIdentity is not null
                && ef.FactoryIdentity is not null
                && string.Equals(_factoryIdentity, ef.FactoryIdentity, StringComparison.Ordinal)) {
            _context = ef.Context;
        } else {
            // The unit of work's source resolution may create its context lazily; a creation failure
            // propagates from its own compensation path and leaves the owned context usable. The owned
            // context is released only after type, source, and binding all match.
            if (ef.SourceKey != SourceKey) {
                throw new InvalidOperationException(
                    $"Cannot join a unit of work bound to a different source or tenant binding; repository context type {typeof(TContext)}.");
            }

            DisposeContext();
            _context = ef.Context;
        }

        _unitOfWork = ef;
    }

    protected override void DisposeContext() {
        ReleaseOriginalTracking();
        var context = _context;
        _context = null;
        context?.Dispose();
    }

    protected override ValueTask DisposeContextAsync() {
        if (_context is null) {
            return ValueTask.CompletedTask;
        }

        ReleaseOriginalTracking();
        var context = _context;
        _context = null;
        return context.DisposeAsync();
    }

    private void ReleaseOriginalTracking() {
        _ownedTracker?.Dispose();
        _ownedTracker = null;
        _unitOfWork = null;
    }

    IQueryable<TEntity>? IEfCoreOriginalStateRepository<TEntity>.FindAdmission(TEntity entity) {
        return _context is not null
            ? (_unitOfWork?.OriginalTracker ?? _ownedTracker)?.FindAdmission(Context, entity)
            : null;
    }

    async Task<OriginalResult<TResult>> IEfCoreOriginalStateRepository<TEntity>.ReadAdmittedAsync<TResult>(
        IQueryable<TEntity>                admitted,
        Expression<Func<TEntity, bool>>    keys,
        Expression<Func<TEntity, TResult>> projection,
        QueryOptions                       options,
        CancellationToken                  ct
    ) {
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        var container = new QueryContainer<TEntity>(this, admitted, options);
        var query = await BuildQueryAsync(container, q => q.Where(keys).Select(projection)
            .Select(value => new OriginalResult<TResult>(true, value)), ct, options);
        return query.SingleOrDefault();
    }

    ValueTask<(bool Handled, OriginalResult<TResult> Result)> IOriginalStateSource<TEntity>.TryReadOriginalAsync<TResult>(
        TEntity                            entity,
        Expression<Func<TEntity, TResult>> projection,
        CancellationToken                  ct,
        QueryOptions                       options
    ) {
        return EfCoreOriginalStateReader<TEntity>.TryReadAdmittedAsync(this, entity, projection, ct, options);
    }
}
