using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Humanizer;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Concurrency;
using LinqToDB.Data;
using LinqToDB.Interceptors;
using LinqToDB.Internal.Interceptors;
using MappingSchema = LinqToDB.Mapping.MappingSchema;
using EntityDescriptor = LinqToDB.Mapping.EntityDescriptor;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Entity.Repository.Conversions;
using Schemata.Entity.Repository.Estimation;
using ConversionType = LinqToDB.Mapping.ConversionType;

namespace Schemata.Entity.LinqToDB;

/// <summary>
///     LINQ to DB implementation of <see cref="RepositoryBase{TEntity}" />.
/// </summary>
/// <remarks>
///     Mutations execute immediately against the data context inside an open transaction.
///     The transaction opens lazily on the first <see cref="AddAsync" /> / <see cref="UpdateAsync" />
///     / <see cref="RemoveAsync" /> when the repository owns its context; once enlisted via
///     <see cref="RepositoryBase{TEntity}.Join" />, the unit of work owns the transaction and
///     this repository executes statements against the shared connection.
/// </remarks>
/// <typeparam name="TContext">The <see cref="DataConnection" /> type.</typeparam>
/// <typeparam name="TEntity">The entity type managed by this repository.</typeparam>
public class LinqToDbRepository<TContext, TEntity> : RepositoryBase<TEntity>, IQueryCacheKeyProvider, IRepositorySource,
    IExpressionPredicateProvider<TEntity>
    where TContext : DataConnection
    where TEntity : class
{
    private sealed record PushableMetadata(
        bool                                                    DirectTextReads,
        FrozenDictionary<MemberInfo, RelationalPredicate.Column> Columns
    );

    private static readonly ConditionalWeakTable<MappingSchema, ConcurrentDictionary<(EstimateProvider Dialect, Type Entity), PushableMetadata>> PushableColumnsCache = new();

    private readonly Func<TContext>    _factory;
    private readonly RepositoryBinding _binding;
    private readonly bool              _hasIdentityProvider;
    private readonly string?           _factoryIdentity;
    private          TContext?         _context;

    /// <summary>
    ///     Initializes a new instance of the <see cref="LinqToDbRepository{TContext,TEntity}" /> class.
    /// </summary>
    /// <param name="sp">The service provider.</param>
    /// <param name="factory">A factory that creates a new <typeparamref name="TContext" /> instance.</param>
    public LinqToDbRepository(IServiceProvider sp, Func<TContext> factory) : base(sp) {
        _factory = factory;
        _binding = sp.GetService<RepositoryBinding>() ?? RepositoryBinding.Default;
        if (factory.Target is IRepositorySourceIdentity identity) {
            _hasIdentityProvider = true;
            _factoryIdentity     = identity.TryGetIdentity(_binding);
        }

        var entity = typeof(TEntity);

        TableName = entity.GetCustomAttribute<TableAttribute>(false)?.Name ?? entity.Name.Pluralize();
    }

    /// <summary>
    ///     The active LINQ to DB connection used by repository operations.
    /// </summary>
    protected virtual TContext Context
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _context ??= _factory();
        }
    }

    /// <summary>
    ///     The table name used for CRUD operations, derived from <see cref="TableAttribute" /> or the pluralized entity name.
    /// </summary>
    public virtual string TableName { get; }

    protected override IQueryable<TEntity> AsQueryable() { return Context.GetTable<TEntity>().TableName(TableName).AsQueryable(); }

    Expression<Func<T, bool>>? IExpressionPredicateProvider<TEntity>.Prepare<T>(
        Expression<Func<T, bool>> predicate, Expression<Func<TEntity, T>>? projection
    ) {
        var context = Context;
        var dialect = EstimateQueries.GetProvider(context.DataProvider.Name);
        var hasInterceptors = context is IInterceptable<IEntityBindingInterceptor> { Interceptor: not null }
                           || context is IInterceptable<IEntityServiceInterceptor> { Interceptor: not null };

        var metadata = context.Options.ConnectionOptions.OnEntityDescriptorCreated is { } onCreated
            ? BuildPushableColumns(context.MappingSchema, context.MappingSchema.GetEntityDescriptor(typeof(TEntity), onCreated), dialect)
            : PushableColumnsCache
                .GetOrCreateValue(context.MappingSchema)
                .GetOrAdd((dialect, typeof(TEntity)), key => BuildPushableColumns(
                    context.MappingSchema,
                    context.MappingSchema.GetEntityDescriptor(typeof(TEntity), null),
                    key.Dialect));

        var compareOrdinalText = false;
        var prepared = RelationalPredicate.Prepare(predicate, projection, FindColumn);
        if (prepared is null) return null;

        return compareOrdinalText
            ? SqliteTextComparison.Instance.VisitAndConvert(prepared, nameof(IExpressionPredicateProvider<TEntity>.Prepare))
            : prepared;

        RelationalPredicate.Column? FindColumn(MemberInfo member) {
            if (!metadata.Columns.TryGetValue(member, out var column)) return null;
            if (column.CompareOrdinalText && (hasInterceptors || !metadata.DirectTextReads)) return null;
            compareOrdinalText |= column.CompareOrdinalText;
            return column;
        }
    }

    private static PushableMetadata BuildPushableColumns(
        MappingSchema    schema,
        EntityDescriptor mapping,
        EstimateProvider dialect
    ) {
        var directTextReads = dialect != EstimateProvider.Sqlite || (
            schema.GetDefaultValue(typeof(string)) is null
            && schema.GetConvertExpression(typeof(string), typeof(string), checkNull: false, createDefault: false, conversionType: ConversionType.FromDatabase) is null
            && typeof(TEntity).GetConstructor(Type.EmptyTypes) is not null
            && mapping.InheritanceMapping.Count == 0 && mapping.InheritanceRoot is null && !mapping.HasCalculatedMembers
            && mapping.Columns.All(static mapped => mapped.SkipOnEntityFetch
                || mapped.MemberName == mapped.MemberInfo.Name && mapped.StorageInfo == mapped.MemberInfo
                && (mapped.MemberInfo is FieldInfo { IsInitOnly: false }
                    || mapped.MemberInfo is PropertyInfo { SetMethod: { } setter }
                    && setter.IsDefined(typeof(CompilerGeneratedAttribute)))));

        var columns = new Dictionary<MemberInfo, RelationalPredicate.Column>();
        foreach (var column in mapping.Columns) {
            if (column.ValueConverter is not null || column.SkipOnEntityFetch) continue;
            var data = column.GetDbDataType(true);
            var store = column.DbType?.ToUpperInvariant();
            var type = Nullable.GetUnderlyingType(column.MemberType) ?? column.MemberType;
            var integral = RelationalPredicate.IsIntegral(type) && data.DataType is DataType.SByte or DataType.Byte
                or DataType.Int16 or DataType.UInt16 or DataType.Int32 or DataType.UInt32 or DataType.Int64;
            var boolean = type == typeof(bool) && data.DataType == DataType.Boolean;
            var guid = type == typeof(Guid) && data.DataType == DataType.Guid;
            var comparable = dialect switch {
                EstimateProvider.Sqlite => (integral || boolean)
                    && (store is null or "INTEGER" or "INT" or "BIGINT" or "SMALLINT" or "TINYINT" or "BIT"),
                EstimateProvider.SqlServer => integral && (store is null or "BIGINT" or "INT" or "SMALLINT" or "TINYINT")
                    || boolean && (store is null or "BIT")
                    || guid && (store is null or "UNIQUEIDENTIFIER")
                    || type == typeof(DateTime) && data.DataType == DataType.DateTime2
                        && (store is null or "DATETIME2" or "DATETIME2(7)") && (column.Precision ?? 7) == 7
                    || type == typeof(DateTimeOffset) && data.DataType == DataType.DateTimeOffset
                        && (store is null or "DATETIMEOFFSET" or "DATETIMEOFFSET(7)") && (column.Precision ?? 7) == 7
                    || type == typeof(decimal) && data.DataType == DataType.Decimal && (store is null or "DECIMAL" or "NUMERIC")
                        && column.Precision.HasValue && column.Scale.HasValue,
                EstimateProvider.PostgreSql => integral && (store is null or "BIGINT" or "INTEGER" or "SMALLINT")
                    || boolean && (store is null or "BOOLEAN")
                    || guid && (store is null or "UUID"),
                EstimateProvider.MySql => integral && (store is null or "BIGINT" or "INT" or "INTEGER" or "SMALLINT" or "TINYINT" or "MEDIUMINT"),
                _ => false,
            };

            var ordinalText = dialect == EstimateProvider.Sqlite
                && type == typeof(string)
                && data.DataType is DataType.NVarChar or DataType.VarChar or DataType.NText or DataType.Text
                && store is null or "TEXT" or "TEXT COLLATE BINARY" or "TEXT COLLATE NOCASE" or "TEXT COLLATE RTRIM"
                && schema.GetConvertExpression(type, type, checkNull: false, createDefault: false, conversionType: ConversionType.ToDatabase) is null
                && schema.GetConvertExpression(data, data.WithSystemType(typeof(DataParameter)), createDefault: false,
                    conversionType: ConversionType.ToDatabase) is null;

            columns[column.MemberInfo] = new(column.CanBeNull, comparable, column.Precision ?? 0, column.Scale ?? 0, ordinalText);
        }

        return new(directTextReads, columns.ToFrozenDictionary());
    }

    Expression<Func<TEntity, bool>>? IExpressionPredicateProvider<TEntity>.PrepareCollectionMember(
        Expression<Func<TEntity, object?>> collection, string value
    ) {
        if (JsonColumnTypes.FindStringCollection(collection, value) is not { } member) return null;
        var context = Context;
        if (EstimateQueries.GetProvider(context.DataProvider.Name) != EstimateProvider.Sqlite) return null;

        var mapping = context.MappingSchema.GetEntityDescriptor(typeof(TEntity), context.Options.ConnectionOptions.OnEntityDescriptorCreated);
        var column = mapping.Columns.FirstOrDefault(candidate => candidate.MemberInfo.HasSameMetadataDefinitionAs(member.Member));
        if (column is null || column.SkipOnEntityFetch
         || column.ValueConverter?.GetType() != typeof(LinqToDbJsonConverter<>).MakeGenericType(member.Type)
         || column.GetDbDataType(true).DataType is not (DataType.Text or DataType.NText or DataType.VarChar or DataType.NVarChar)) return null;

        Expression<Func<string>> parameter = () => value;
        var match = Expression.Call(SqliteCollectionContainsMethod, member, parameter.Body);
        return Expression.Lambda<Func<TEntity, bool>>(match, collection.Parameters);
    }

    private static readonly MethodInfo SqliteCollectionContainsMethod = ((Func<object?, string, bool>)SqliteCollectionContains).Method;

    [Sql.Expression("EXISTS (SELECT 1 FROM json_each({0}) AS member WHERE member.type = 'text' AND member.value COLLATE BINARY = {1})",
        ServerSideOnly = true, IsPredicate = true)]
    private static bool SqliteCollectionContains(object? collection, string value) =>
        throw new InvalidOperationException("SQLite collection membership requires native SQL translation.");
    private sealed class SqliteTextComparison : ExpressionVisitor
    {
        internal static readonly SqliteTextComparison Instance = new();

        private static readonly MethodInfo BinaryCollation = ((Func<string?, string?>)CollateBinary).Method;

        protected override Expression VisitBinary(BinaryExpression node) {
            if (node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual) || node.Left.Type != typeof(string)
             || node.Left is ConstantExpression { Value: null } || node.Right is ConstantExpression { Value: null }) {
                return base.VisitBinary(node);
            }

            var left = BindText(node.Left);
            var right = BindText(node.Right);
            if (node.Left is ConstantExpression) {
                right = Expression.Call(BinaryCollation, right);
            } else {
                left = Expression.Call(BinaryCollation, left);
            }

            return node.Update(left, node.Conversion, right);
        }

        private static Expression BindText(Expression operand) {
            if (operand is not ConstantExpression { Value: string text }) return operand;

            // SQL source cannot contain an embedded NUL; a captured value binds as a parameter.
            Expression<Func<string>> parameter = () => text;
            return parameter.Body;
        }

        [Sql.Expression("{0} COLLATE BINARY", ServerSideOnly = true)]
        private static string? CollateBinary(string? value) =>
            throw new InvalidOperationException("SQLite collation requires native SQL translation.");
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

        try {
            await Context.InsertAsync(entity, TableName, token: ct);
        } catch (Exception ex) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(ex)) {
            // The SQL executes here, before any unit-of-work commit, so the provider's unique
            // violation must be classified at this actual execution boundary.
            throw CreateAlreadyExists(ex, entity);
        } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
            throw new AbortedException(innerException: ex);
        }

        StageWrite();

        return MutationResult.Applied;
    }

    /// <summary>
    ///     Runs the add-advisor chain per entity, then persists the survivors with a single
    ///     bulk-copy round trip instead of one insert per entity.
    /// </summary>
    public override async Task AddRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var staged = new List<TEntity>();
        foreach (var entity in entities) {
            ct.ThrowIfCancellationRequested();
            if (await RunAddAdvisorsAsync(entity, options, ct) == AdviseResult.Continue) {
                staged.Add(entity);
            }
        }

        if (staged.Count == 0) {
            return;
        }

        EnsureWriteUnitOfWork();
        TrackEvictionSuppression(options.IgnoreCacheEviction);

        try {
            await Context.GetTable<TEntity>().TableName(TableName).BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.ProviderSpecific }, staged, ct);
        } catch (Exception ex) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(ex)) {
            // A batch cannot identify which row collided, so the error names the resource type
            // without guessing a conflicting resource name.
            throw CreateAlreadyExists(ex, entity: null);
        } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
            throw new AbortedException(innerException: ex);
        }

        // One type-level write fact per successful bulk copy; no entity journal is kept.
        StageWrite();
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

        if (IsConcurrencyControlled) {
            int rows;
            try {
                rows = await Context.GetTable<TEntity>().TableName(TableName).UpdateOptimisticWithRefreshAsync(entity, ct);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(ex)) {
                // The optimistic UPDATE executes here, before any unit-of-work commit: a
                // matching version that moves a column onto an existing unique value fails at
                // this boundary and becomes ALREADY_EXISTS, while a stale version still fails
                // the zero-row check below as ABORTED.
                throw CreateAlreadyExists(ex, entity);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
                throw new AbortedException(innerException: ex);
            }

            if (rows == 0) {
                throw SchemataResourceErrors.ConditionalWriteConflict(typeof(TEntity), (entity as ICanonicalName)?.CanonicalName);
            }
        } else {
            try {
                await Context.UpdateAsync(entity, TableName, token: ct);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(ex)) {
                // An update that moves a column onto an existing unique value fails at execution
                // time, before the unit-of-work commit classifier could see it.
                throw CreateAlreadyExists(ex, entity);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
                throw new AbortedException(innerException: ex);
            }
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

        if (IsConcurrencyControlled) {
            int rows;
            try {
                rows = await Context.GetTable<TEntity>().TableName(TableName).DeleteOptimisticAsync(entity, ct);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
                throw new AbortedException(innerException: ex);
            }

            if (rows == 0) {
                throw SchemataResourceErrors.ConditionalWriteConflict(typeof(TEntity), (entity as ICanonicalName)?.CanonicalName);
            }
        } else {
            try {
                await Context.DeleteAsync(entity, TableName, token: ct);
            } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
                throw new AbortedException(innerException: ex);
            }
        }

        StageWrite();

        return MutationResult.Applied;
    }

    public override async Task RemoveRangeAsync(IEnumerable<TEntity> entities, CancellationToken ct = default, MutationOptions options = default) {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        try {
            await base.RemoveRangeAsync(entities, ct, options);
        } catch (AbortedException) {
            throw;
        } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
            throw new AbortedException(innerException: ex);
        }
    }

    /// <summary>
    ///     Builds the consumer-facing ALREADY_EXISTS error for a unique-constraint violation raised
    ///     at the actual SQL execution boundary. The provider exception never crosses the wire; the
    ///     error carries the entity type and, when the colliding row is identifiable, its canonical
    ///     resource name.
    /// </summary>
    private static AlreadyExistsException CreateAlreadyExists(Exception exception, TEntity? entity) {
        return SchemataResourceErrors.AlreadyExists(typeof(TEntity), (entity as ICanonicalName)?.CanonicalName, innerException: exception);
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
        CancellationToken                               ct      = default,
        QueryOptions                                    options = default
    ) {
        ct.ThrowIfCancellationRequested();
        TrackEvictionSuppression(options.IgnoreCacheEviction);
        var provider = EstimateQueries.GetProvider(Context.DataProvider.Name);
        if (provider is EstimateProvider.None) return null;
        var query = await BuildQueryAsync(predicate, ct, options);

        if (provider is EstimateProvider.Sqlite) {
            if (!EstimateQueries.IsTableRoot<TEntity>(query.Expression, TableName)) return null;
            var mapping = Context.MappingSchema.GetEntityDescriptor(typeof(TEntity), Context.Options.ConnectionOptions.OnEntityDescriptorCreated);
            if (mapping.QueryFilterLambda is not null || mapping.QueryFilterFunc is not null
             || mapping.InheritanceMapping.Count != 0 || mapping.InheritanceRoot is not null
             || mapping.HasCalculatedMembers || mapping.SchemaName is not null || mapping.DatabaseName is not null) return null;
            var exists = await Context.ExecuteAsync<long>(
                "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1')", ct);
            if (exists == 0) return null;
            var stat = await Context.ExecuteAsync<string?>(
                "SELECT stat FROM sqlite_stat1 WHERE tbl = @t AND (idx IS NULL OR idx IN "
                + "(SELECT name FROM pragma_index_list(@t) WHERE partial = 0)) ORDER BY idx LIMIT 1", ct, new DataParameter("@t", TableName));
            if (stat is null) return null;
            var end = stat.IndexOf(' ');
            var cardinality = end < 0 ? stat.AsSpan() : stat.AsSpan(0, end);
            if (!long.TryParse(cardinality, NumberStyles.None, CultureInfo.InvariantCulture, out var rows)) {
                throw new FormatException("Invalid SQLite table cardinality statistic.");
            }
            return rows;
        }

        if (provider is EstimateProvider.MySql && EstimateQueries.HasMySqlUnsupportedShape(query.Expression)) return null;
        var sql = query.ToSqlQuery(new() { InlineParameters = false });
        var parameters = sql.Parameters.ToArray();
        switch (provider) {
            case EstimateProvider.PostgreSql:
                return QueryPlanEstimate.Parse(await Context.ExecuteAsync<string>("EXPLAIN (FORMAT JSON) " + sql.Sql, ct, parameters),
                    QueryEstimateProvider.PostgreSql);
            case EstimateProvider.MySql:
                return QueryPlanEstimate.Parse(await Context.ExecuteAsync<string>("EXPLAIN FORMAT=JSON " + sql.Sql, ct, parameters),
                    QueryEstimateProvider.MySql);
            case EstimateProvider.SqlServer:
                if (((IDataContext)Context).CloseAfterUse) return null;
                var connection = await Context.OpenDbConnectionAsync(ct);
                return await QueryPlanEstimate.EstimateSqlServerAsync(connection, Context.CommandTimeout,
                    token => Context.ExecuteAsync<string>(sql.Sql, token, parameters),
                    async (text, timeout, token) => {
                        await using var mode = connection.CreateCommand();
                        mode.Transaction = Context.Transaction;
                        if (timeout >= 0) mode.CommandTimeout = timeout;
                        mode.CommandText = text;
                        await mode.ExecuteNonQueryAsync(token);
                    }, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, null);
        }
    }

    /// <summary>
    ///     Builds a stable cache key for the query's translated SQL. Returns
    ///     <see langword="null" /> for SQLite in-memory connections, whose connection string
    ///     cannot identify a specific database across scopes.
    /// </summary>
    /// <param name="query">The translated query.</param>
    /// <typeparam name="TResult">The query result element type.</typeparam>
    /// <returns>The hashed cache key, or <see langword="null" /> when caching must be disabled.</returns>
    public string? GetQueryCacheKey<TResult>(IQueryable<TResult> query) {
        var source = Context.ConnectionString;
        if (string.IsNullOrEmpty(source)
         || (Context.DataProvider.Name.StartsWith("SQLite", StringComparison.OrdinalIgnoreCase) && LinqToDbSourceKeys.IsEphemeralDataSource(source))) {
            return null;
        }

        var sql = query.ToSqlQuery(new() { InlineParameters = false });

        return QueryCacheKey.Create(
            Context.DataProvider.Name,
            source,
            sql.Sql,
            sql.Parameters.Select(p => (p.Name ?? string.Empty, $"{p.DataType}:{p.DbType}", (object?)p.Value)));
    }

    /// <inheritdoc />
    public string SourceKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return LinqToDbSourceKeys.CreateKey(Context, _factory, _binding);
        }
    }

    protected override IUnitOfWork CreateUnitOfWork(IsolationLevel? isolationLevel) {
        return new LinqToDbUnitOfWork<TContext>(_factory, ServiceProvider, isolationLevel);
    }

    protected override void AttachContext(IUnitOfWork uow) {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (uow is not LinqToDbUnitOfWork<TContext> db) {
            throw new InvalidOperationException($"UoW of type {
                uow.GetType()
            } is not compatible with {
                typeof(TContext)
            }.");
        }

        if (_context is null
         && ReferenceEquals(db.Factory, _factory)
         && (!_hasIdentityProvider || _factoryIdentity is not null)) {
            if (db.Binding != _binding) {
                throw new InvalidOperationException(
                    $"Cannot join a unit of work bound to a different source or tenant binding; repository context type {typeof(TContext)}.");
            }

            _context = db.Context;
            return;
        }

        if (_context is null
         && _factoryIdentity is not null
         && db.FactoryIdentity is not null
         && string.Equals(_factoryIdentity, db.FactoryIdentity, StringComparison.Ordinal)) {
            _context = db.Context;
            return;
        }

        // Source resolution may open the unit of work's connection and begin its transaction; a
        // failure propagates from its own compensation path and leaves the owned context usable.
        // The owned context is released only after type, source, and binding all match.
        if (db.SourceKey != SourceKey) {
            throw new InvalidOperationException(
                $"Cannot join a unit of work bound to a different source or tenant binding; repository context type {typeof(TContext)}.");
        }

        _context?.Dispose();

        _context = db.Context;
    }

    protected override void DisposeContext() {
        _context?.Dispose();
        _context = null;
    }

    protected override ValueTask DisposeContextAsync() {
        if (_context is null) {
            return ValueTask.CompletedTask;
        }

        var context = _context;
        _context = null;
        return context.DisposeAsync();
    }
}
