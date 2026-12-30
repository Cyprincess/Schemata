using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Advice;
using Schemata.Entity.EntityFrameworkCore.Conversions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Entity.Repository.Conversions;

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
    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<(string? Provider, Type Entity), FrozenDictionary<MemberInfo, RelationalPredicate.Column>>> PushableColumnsCache = new();

    private static readonly MethodInfo AsNoTrackingMethod = typeof(EntityFrameworkQueryableExtensions)
       .GetMethods(BindingFlags.Public | BindingFlags.Static)
       .Single(static method => method.Name == nameof(EntityFrameworkQueryableExtensions.AsNoTracking)
                              && method.GetGenericArguments().Length == 1
                              && method.GetParameters().Length == 1);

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

    Expression<Func<T, bool>>? IExpressionPredicateProvider<TEntity>.Prepare<T>(
        Expression<Func<T, bool>> predicate, Expression<Func<TEntity, T>>? projection
    ) {
        var database = Context.Database;
        if (!database.IsRelational()) return null;

        var columns = GetPushableColumns(Context, Context.Model, database.ProviderName);
        if (columns is null) return null;

        var parameterizeText = false;
        var prepared = RelationalPredicate.Prepare(predicate, projection, FindColumn);
        if (prepared is null) return null;

        return parameterizeText
            ? SqliteTextParameters.Instance.VisitAndConvert(prepared, nameof(IExpressionPredicateProvider<TEntity>.Prepare))
            : prepared;

        RelationalPredicate.Column? FindColumn(MemberInfo member) {
            if (!columns.TryGetValue(member, out var column)) return null;
            parameterizeText |= column.CompareOrdinalText;
            return column;
        }
    }

    private static FrozenDictionary<MemberInfo, RelationalPredicate.Column>? GetPushableColumns(
        DbContext context,
        IModel    model,
        string?   providerName
    ) {
        var byType = PushableColumnsCache.GetOrCreateValue(model);
        return byType.GetOrAdd((providerName, typeof(TEntity)), key => BuildPushableColumns(context, model, key.Provider));
    }

    private static FrozenDictionary<MemberInfo, RelationalPredicate.Column> BuildPushableColumns(
        DbContext context,
        IModel    model,
        string?   providerName
    ) {
        var entity = model.FindEntityType(typeof(TEntity));
        if (entity is null) {
            return FrozenDictionary<MemberInfo, RelationalPredicate.Column>.Empty;
        }

        var map             = new Dictionary<MemberInfo, RelationalPredicate.Column>();
        var hasDerivedTypes = entity.GetDerivedTypes().Any();
        var designModel     = (IModel?)null;
        var modelCollation  = (string?)null;

        foreach (var property in entity.GetProperties()) {
            var member = property.PropertyInfo ?? (MemberInfo?)property.FieldInfo;
            if (member is null) continue;

            var mapping = property.GetRelationalTypeMapping();
            if (mapping.Converter is not null) continue;

            var store    = mapping.StoreTypeNameBase.ToUpperInvariant();
            var type     = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            var integral = RelationalPredicate.IsIntegral(type) || type.IsEnum && RelationalPredicate.IsIntegral(Enum.GetUnderlyingType(type));
            var comparable = providerName switch {
                "Microsoft.EntityFrameworkCore.Sqlite" => (integral || type == typeof(bool))
                    && (store is "INTEGER" or "INT" or "BIGINT" or "SMALLINT" or "TINYINT"),
                "Microsoft.EntityFrameworkCore.SqlServer" => integral && (store is "BIGINT" or "INT" or "SMALLINT" or "TINYINT")
                    || type == typeof(bool) && store == "BIT"
                    || type == typeof(Guid) && store == "UNIQUEIDENTIFIER"
                    || type == typeof(DateTime) && (mapping.StoreType.ToUpperInvariant() is "DATETIME2" or "DATETIME2(7)")
                        && (mapping.Precision ?? 7) == 7
                    || type == typeof(DateTimeOffset) && (mapping.StoreType.ToUpperInvariant() is "DATETIMEOFFSET" or "DATETIMEOFFSET(7)")
                        && (mapping.Precision ?? 7) == 7
                    || type == typeof(decimal) && (store is "DECIMAL" or "NUMERIC")
                        && mapping.Precision.HasValue && mapping.Scale.HasValue,
                "Npgsql.EntityFrameworkCore.PostgreSQL" => integral && (store is "BIGINT" or "INTEGER" or "SMALLINT")
                    || type == typeof(bool) && store == "BOOLEAN"
                    || type == typeof(Guid) && store == "UUID",
                "Pomelo.EntityFrameworkCore.MySql" or "MySql.EntityFrameworkCore" =>
                    integral && (store is "BIGINT" or "INT" or "INTEGER" or "SMALLINT" or "TINYINT" or "MEDIUMINT"),
                _ => false,
            };

            var ordinalText = false;
            if (type == typeof(string) && store == "TEXT"
             && providerName == "Microsoft.EntityFrameworkCore.Sqlite"
             && (property.FieldInfo is not { } field || field == member
                 || field.DeclaringType == member.DeclaringType && field.Name == $"<{member.Name}>k__BackingField")
             && (member is not PropertyInfo { GetMethod: { IsVirtual: true, IsFinal: false } }
                 || !hasDerivedTypes)) {
                designModel ??= context.GetService<IDesignTimeModel>().Model;
                modelCollation ??= designModel.GetCollation() ?? "BINARY";
                var declared = designModel.FindEntityType(typeof(TEntity))?.FindProperty(member.Name);
                ordinalText = declared is not null
                    && (declared.GetCollation() ?? modelCollation)
                        .Equals("BINARY", StringComparison.OrdinalIgnoreCase);
            }

            var column = new RelationalPredicate.Column(property.IsNullable, comparable, mapping.Precision ?? 0, mapping.Scale ?? 0, ordinalText);
            map[member] = column;
            if (property.PropertyInfo is not null && property.FieldInfo is not null) {
                map[property.FieldInfo] = column;
            }
        }

        return map.ToFrozenDictionary();
    }

    Expression<Func<TEntity, bool>>? IExpressionPredicateProvider<TEntity>.PrepareCollectionMember(
        Expression<Func<TEntity, object?>> collection, string value
    ) {
        if (JsonColumnTypes.FindStringCollection(collection, value) is not { } member
         || Context.Database.ProviderName != SqliteJsonCollection.Provider
         || Context.Model.FindDbFunction(SqliteJsonCollection.EachMethod) is null
         || Context.Model.FindEntityType(typeof(TEntity))?.FindProperty(member.Member.Name) is not { } property
         || (property.PropertyInfo ?? (MemberInfo?)property.FieldInfo)?.HasSameMetadataDefinitionAs(member.Member) != true) {
            return null;
        }

        var mapping = property.GetRelationalTypeMapping();
        if (!mapping.StoreTypeNameBase.Equals("TEXT", StringComparison.OrdinalIgnoreCase)
         || mapping.Converter?.GetType() != typeof(EfCoreJsonValueConverter<>).MakeGenericType(member.Type)) return null;

        var name = property.Name;
        return row => SqliteJsonCollection.Each(EF.Property<string>(row, name))
            .Any(entry => entry.Kind == "text" && EF.Functions.Collate(entry.Value, "BINARY") == value);
    }

    private sealed class SqliteTextParameters : ExpressionVisitor
    {
        internal static readonly SqliteTextParameters Instance = new();

        protected override Expression VisitConstant(ConstantExpression node) {
            if (node.Value is not string text || node.Type != typeof(string)) return node;

            // SQLite SQL text cannot contain an embedded NUL; captured values bind as parameters.
            Expression<Func<string>> parameter = () => text;
            return parameter.Body;
        }
    }

    /// <inheritdoc />
    public override IQueryable<TResult> AsDetachedQuery<TResult>(IQueryable<TResult> query) {
        if (typeof(TResult).IsValueType || typeof(TResult) == typeof(string)) {
            return query;
        }

        return query.Provider.CreateQuery<TResult>(
            Expression.Call(AsNoTrackingMethod.MakeGenericMethod(typeof(TResult)), query.Expression));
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
