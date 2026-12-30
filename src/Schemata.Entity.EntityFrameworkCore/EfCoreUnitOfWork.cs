using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;

namespace Schemata.Entity.EntityFrameworkCore;

/// <summary>
///     Unit of work for Entity Framework Core, coordinating writes across repositories that share
///     the same <see cref="DbContext" />. EF Core buffers changes in the change tracker, so a single
///     <see cref="DbContext.SaveChangesAsync(CancellationToken)" /> at commit persists every enlisted
///     repository's work atomically through the provider's save pipeline. This keeps the unit of
///     work usable against providers such as the in-memory provider and lets concurrent standalone
///     writers serialize at save time after staging completes.
/// </summary>
/// <typeparam name="TContext">The <see cref="DbContext" /> type.</typeparam>
public sealed class EfCoreUnitOfWork<TContext> : IUnitOfWork<TContext>, IRepositorySource
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext>                         _factory;
    private readonly RepositoryBinding                                   _binding;
    private readonly IsolationLevel?                                     _isolationLevel;
    private readonly string?                                             _factoryIdentity;
    private readonly IOriginalStateCapturePolicy?                       _originals;
    private          EfCoreOriginalTracker?                              _originalTracker;
    private          IDbContextTransaction?                              _transaction;
    private          IsolationLevel?                                     _activeIsolationLevel;
    private          List<Action>?                                          _preparations;
    private          List<(int Order, Func<CancellationToken, Task> Sink)>? _committed;
    private          List<Action>?                                          _rollback;
    private          TContext?                                              _context;
    private          string?                                                _sourceKey;
    private          List<(PropertyEntry Property, object? Value)>?    _rotated;
    private          Completion                                         _completion;
    private          bool                                               _disposed;

    private enum Completion
    {
        Open,
        Committed,
        RolledBack,
        Unknown,
    }

    /// <summary>
    ///     Initializes a new instance of <see cref="EfCoreUnitOfWork{TContext}" />.
    /// </summary>
    /// <param name="factory">The database context factory.</param>
    /// <param name="sp">The service provider the unit of work is constructed in.</param>
    /// <param name="isolationLevel">The requested isolation, or <see langword="null" /> for the existing save pipeline.</param>
    public EfCoreUnitOfWork(IDbContextFactory<TContext> factory, IServiceProvider sp, IsolationLevel? isolationLevel = null) {
        _factory         = factory;
        _binding         = sp.GetService<RepositoryBinding>() ?? RepositoryBinding.Default;
        _isolationLevel  = isolationLevel;
        _factoryIdentity = factory is IRepositorySourceIdentity identity ? identity.TryGetIdentity(_binding) : null;
        _originals       = sp.GetService<IOriginalStateCapturePolicy>();
    }

    #region IUnitOfWork<TContext> Members

    public TContext Context
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completion != Completion.Open) {
                throw new InvalidOperationException("Unit of work already completed. Resolve a new IUnitOfWork instance from a fresh scope to start another transaction.");
            }

            if (_context is not null) {
                return _context;
            }

            var context = _factory.CreateDbContext();
            try {
                var sourceKey = _sourceKey ?? EfCoreSourceKeys.CreateKey(context, _factory, _binding);
                if (_isolationLevel is { } isolation) {
                    if (!context.Database.IsRelational()) {
                        throw new NotSupportedException("The EF Core provider cannot begin a transaction at the requested isolation level.");
                    }

                    _transaction          = context.Database.BeginTransaction(isolation);
                    _activeIsolationLevel = ResolveEffectiveIsolationLevel(_transaction, isolation);
                }

                return SetContext(context, sourceKey);
            }
            catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
                context.Dispose();
                _transaction          = null;
                _activeIsolationLevel = null;
                throw new AbortedException(innerException: ex);
            }
            catch {
                context.Dispose();
                _transaction          = null;
                _activeIsolationLevel = null;
                throw;
            }
        }
    }

    /// <inheritdoc />
    public string SourceKey { get { return _sourceKey ??= EfCoreSourceKeys.CreateKey(Context, _factory, _binding); } }

    internal IDbContextFactory<TContext> Factory => _factory;

    internal RepositoryBinding Binding => _binding;

    internal string? FactoryIdentity => _factoryIdentity;

    internal EfCoreOriginalTracker? OriginalTracker => _originalTracker;

    private void ReleaseOriginalTracking() {
        _originalTracker?.Dispose();
        _originalTracker = null;
    }

    private TContext SetContext(TContext context, string sourceKey) {
        if (_originals is not null) {
            _originalTracker ??= new(context, _originals);
        }

        _sourceKey = sourceKey;
        _context   = context;
        return context;
    }

    /// <summary>
    ///     Asynchronously initializes the unit of work's <see cref="DbContext" /> and, when an
    ///     isolation level was requested at creation, begins the database transaction asynchronously.
    /// </summary>
    public async ValueTask<TContext> EnsureContextAsync(CancellationToken ct = default) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completion != Completion.Open) {
            throw new InvalidOperationException("Unit of work already completed. Resolve a new IUnitOfWork instance from a fresh scope to start another transaction.");
        }

        if (_context is not null) {
            return _context;
        }

        var context = await _factory.CreateDbContextAsync(ct);
        try {
            var sourceKey = _sourceKey ?? EfCoreSourceKeys.CreateKey(context, _factory, _binding);
            if (_isolationLevel is { } isolation) {
                if (!context.Database.IsRelational()) {
                    throw new NotSupportedException("The EF Core provider cannot begin a transaction at the requested isolation level.");
                }

                _transaction          = await context.Database.BeginTransactionAsync(isolation, ct);
                _activeIsolationLevel = ResolveEffectiveIsolationLevel(_transaction, isolation);
            }

            return SetContext(context, sourceKey);
        } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
            await context.DisposeAsync();
            _transaction          = null;
            _activeIsolationLevel = null;
            throw new AbortedException(innerException: ex);
        } catch {
            await context.DisposeAsync();
            _transaction          = null;
            _activeIsolationLevel = null;
            throw;
        }
    }

    /// <summary>
    ///     Asynchronously ensures the context is initialized and begins a database transaction.
    /// </summary>
    public async ValueTask<IDbContextTransaction> BeginTransactionAsync(
        IsolationLevel?   isolationLevel = null,
        CancellationToken ct             = default
    ) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completion != Completion.Open) {
            throw new InvalidOperationException("Unit of work already completed. Resolve a new IUnitOfWork instance from a fresh scope to start another transaction.");
        }

        var target = isolationLevel ?? _isolationLevel;
        if (_transaction is not null) {
            if (isolationLevel is { } requested
             && requested != IsolationLevel.Unspecified
             && _activeIsolationLevel != requested) {
                throw new InvalidOperationException("A transaction is already active on this unit of work at a different isolation level.");
            }

            return _transaction;
        }

        var context = _context ?? await _factory.CreateDbContextAsync(ct);
        try {
            var sourceKey = _sourceKey ?? EfCoreSourceKeys.CreateKey(context, _factory, _binding);
            if (!context.Database.IsRelational()) {
                throw new NotSupportedException("The EF Core provider cannot begin a transaction at the requested isolation level.");
            }

            _transaction = target is { } isolation
                ? await context.Database.BeginTransactionAsync(isolation, ct)
                : await context.Database.BeginTransactionAsync(ct);
            _activeIsolationLevel = ResolveEffectiveIsolationLevel(_transaction, target);
            SetContext(context, sourceKey);
            return _transaction;
        } catch (Exception ex) when (DatabaseErrorClassifier.IsTransientConflict(ex)) {
            if (_context is null) {
                await context.DisposeAsync();
            }

            _transaction          = null;
            _activeIsolationLevel = null;
            throw new AbortedException(innerException: ex);
        } catch {
            if (_context is null) {
                await context.DisposeAsync();
            }

            _transaction          = null;
            _activeIsolationLevel = null;
            throw;
        }
    }

    public async Task CommitAsync(CancellationToken ct = default) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completion != Completion.Open) {
            throw new InvalidOperationException("Unit of work already completed.");
        }

        var saveEntered = false;
        var commitEntered = false;
        var transaction = _transaction;
        try {
            if (_context is { } context) {
                RotateConcurrencyTokens(context);

                if (_preparations is not null) {
                    foreach (var preparation in _preparations) {
                        preparation();
                    }

                    _preparations.Clear();
                }

                saveEntered = true;
                await context.SaveChangesAsync(ct);
                if (transaction is not null) {
                    commitEntered = true;
                    await transaction.CommitAsync(ct);
                }
            }
        } catch (Exception ex) {
            _completion = Completion.Unknown;
            var unique = DatabaseErrorClassifier.IsUniqueConstraintViolation(ex);
            // An implicit save can already be durable when an entryless exception is reported.
            var rejectedWrite = saveEntered && !commitEntered && ex is DbUpdateConcurrencyException { Entries.Count: > 0 };
            var failure = unique ? CreateAlreadyExistsException(ex) : CreateConcurrencyException(ex, rejectedWrite);
            if (ReferenceEquals(failure, ex) && DatabaseErrorClassifier.IsTransientConflict(ex)) {
                failure = new AbortedException(innerException: ex);
            }

            List<Exception>? failures = [failure];
            try {
                RestoreConcurrencyTokens();
            } catch (Exception restore) {
                failures.Add(restore);
            }

            if (transaction is not null) {
                try {
                    await transaction.RollbackAsync(CancellationToken.None);
                    if (!commitEntered) PublishRollback(ref failures);
                } catch (Exception rollback) {
                    (failures ??= []).Add(rollback);
                }

                try {
                    await transaction.DisposeAsync();
                } catch (Exception cleanup) {
                    (failures ??= []).Add(cleanup);
                }

                _transaction          = null;
                _activeIsolationLevel = null;
            } else if (!saveEntered || unique || rejectedWrite) {
                PublishRollback(ref failures);
            }

            _committed?.Clear();
            _preparations?.Clear();
            _rollback?.Clear();

            if (failures is { Count: > 1 }) {
                throw new AggregateException(failures);
            }

            if (!ReferenceEquals(failure, ex)) {
                throw failure;
            }

            throw;
        }

        _completion = Completion.Committed;
        _rotated?.Clear();

        // Post-commit: the database stays committed and the mutation never replays, whatever sinks do.
        List<Exception>? errors = null;
        if (_committed is { } committed) {
            _committed = null;
            foreach (var (_, sink) in committed) {
                try {
                    await sink(ct);
                } catch (Exception ex) {
                    (errors ??= []).Add(ex);
                }
            }
        }

        if (_transaction is not null) {
            try {
                await _transaction.DisposeAsync();
            } catch (Exception ex) {
                (errors ??= []).Add(ex);
            }

            _transaction          = null;
            _activeIsolationLevel = null;
        }

        _rollback?.Clear();

        if (errors is not null) {
            throw errors.Count == 1 ? errors.First() : new AggregateException(errors);
        }
    }

    private static IsolationLevel ResolveEffectiveIsolationLevel(
        IDbContextTransaction transaction,
        IsolationLevel?       requested
    ) {
        var effective = transaction.GetDbTransaction().IsolationLevel;
        if (effective != IsolationLevel.Unspecified) {
            return effective;
        }

        return requested ?? IsolationLevel.Unspecified;
    }

    private static Exception CreateConcurrencyException(Exception exception, bool rejectedWrite) {
        if (exception is not DbUpdateConcurrencyException concurrency) {
            return exception;
        }

        if (concurrency.Entries.Count == 1) {
            var entity = concurrency.Entries[0].Entity;
            var name = (entity as ICanonicalName)?.CanonicalName;
            return rejectedWrite
                ? SchemataResourceErrors.ConditionalWriteConflict(entity.GetType(), name)
                : SchemataResourceErrors.Aborted(entity.GetType(), name);
        }

        return rejectedWrite
            ? SchemataResourceErrors.ConditionalWriteConflict()
            : new AbortedException(innerException: concurrency);
    }

    private void RotateConcurrencyTokens(TContext context) {
        foreach (var entry in context.ChangeTracker.Entries()) {
            if (entry.State != EntityState.Modified) {
                continue;
            }

            foreach (var property in entry.Properties) {
                if (property.Metadata.IsConcurrencyToken && property.Metadata.ClrType == typeof(Guid)) {
                    (_rotated ??= []).Add((property, property.CurrentValue));
                    property.CurrentValue = Guid.NewGuid();
                }
            }
        }
    }

    private void RestoreConcurrencyTokens() {
        if (_rotated is null) {
            return;
        }

        foreach (var (property, value) in _rotated) {
            property.CurrentValue = value;
        }

        _rotated.Clear();
    }

    private static AlreadyExistsException CreateAlreadyExistsException(Exception exception) {
        if (exception is not DbUpdateException ex) {
            return new(innerException: exception);
        }

        // Only an identity the provider actually confirms is exposed: exactly one tracked entry
        // identifies the colliding row; zero or several entries leave the conflict ambiguous
        // (a bulk save may hold many candidates), so no name is guessed.
        var entries = ex.Entries;
        return ClassifyUniqueIdentity(entries.Count == 1 ? [entries[0].Entity] : [], exception);
    }

    /// <summary>
    ///     Applies the unique-violation identity policy to the candidate entities the provider
    ///     reported: a single candidate exposes its canonical resource name, while zero or
    ///     several candidates leave the conflict ambiguous and expose no name.
    /// </summary>
    public static AlreadyExistsException ClassifyUniqueIdentity(IReadOnlyList<object?> candidates, Exception? innerException = null) {
        if (candidates.Count != 1) {
            return new(innerException: innerException);
        }

        var entity = candidates[0];
        return entity is null
                   ? new(innerException: innerException)
                   : SchemataResourceErrors.AlreadyExists(entity.GetType(), (entity as ICanonicalName)?.CanonicalName, innerException: innerException);
    }

    public async Task RollbackAsync(CancellationToken ct = default) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completion != Completion.Open) {
            return;
        }

        _completion = Completion.Unknown;
        List<Exception>? errors = null;
        try {
            if (_transaction is not null) await _transaction.RollbackAsync(ct);
            PublishRollback(ref errors);
        } catch (Exception ex) {
            (errors ??= []).Add(ex);
        }

        if (_transaction is not null) {
            try {
                await _transaction.DisposeAsync();
            } catch (Exception ex) {
                (errors ??= []).Add(ex);
            }

            _transaction          = null;
            _activeIsolationLevel = null;
        }

        _committed?.Clear();
        _preparations?.Clear();
        _rollback?.Clear();

        if (errors is not null) {
            throw errors.Count == 1 ? errors.First() : new AggregateException(errors);
        }
    }

    private void PublishRollback(ref List<Exception>? errors) {
        _completion = Completion.RolledBack;
        if (_rollback is not { } rollback) return;

        _rollback = null;
        foreach (var reset in rollback) {
            try { reset(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        List<Exception>? errors = null;
        if (_completion == Completion.Open) {
            _completion = Completion.Unknown;
            try {
                _transaction?.Rollback();
                PublishRollback(ref errors);
            } catch (Exception error) {
                (errors ??= []).Add(error);
            }
        }

        try {
            _transaction?.Dispose();
        } catch (Exception error) {
            (errors ??= []).Add(error);
        }

        _transaction          = null;
        _activeIsolationLevel = null;
        _committed?.Clear();
        _rollback?.Clear();
        _preparations?.Clear();
        _rotated?.Clear();

        ReleaseOriginalTracking();
        try {
            _context?.Dispose();
        } catch (Exception error) {
            (errors ??= []).Add(error);
        }

        _context  = null;
        _disposed = true;
        GC.SuppressFinalize(this);

        if (errors is not null) {
            if (errors.Count == 1) {
                ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException(errors);
        }
    }

    public async ValueTask DisposeAsync() {
        if (_disposed) {
            return;
        }

        List<Exception>? errors = null;
        if (_completion == Completion.Open) {
            _completion = Completion.Unknown;
            try {
                if (_transaction is not null) {
                    await _transaction.RollbackAsync(CancellationToken.None);
                }

                PublishRollback(ref errors);
            } catch (Exception error) {
                (errors ??= []).Add(error);
            }
        }

        try {
            if (_transaction is not null) {
                await _transaction.DisposeAsync();
            }
        } catch (Exception error) {
            (errors ??= []).Add(error);
        }

        _transaction          = null;
        _activeIsolationLevel = null;
        _committed?.Clear();
        _rollback?.Clear();
        _preparations?.Clear();
        _rotated?.Clear();

        ReleaseOriginalTracking();
        try {
            if (_context is not null) {
                await _context.DisposeAsync();
            }
        } catch (Exception error) {
            (errors ??= []).Add(error);
        }

        _context  = null;
        _disposed = true;
        GC.SuppressFinalize(this);

        if (errors is not null) {
            if (errors.Count == 1) {
                ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException(errors);
        }
    }

    #endregion

    #region IUnitOfWork Members

    void IUnitOfWork.AddCommitSink(int order, Func<CancellationToken, Task> sink) {
        var committed = _committed ??= [];

        // Stable ordered insert: ascending order, equal orders keep registration sequence.
        var index = committed.Count;
        while (index > 0 && committed[index - 1].Order > order) {
            index--;
        }

        committed.Insert(index, (order, sink));
    }

    void IUnitOfWork.AddRollbackSink(Action reset) { (_rollback ??= []).Add(reset); }

    void IUnitOfWork.AddSavePreparation(Action preparation) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completion != Completion.Open) {
            throw new InvalidOperationException("Unit of work already completed.");
        }

        // Queued: EF Core buffers writes, so the projection runs at the commit boundary after the
        // concurrency-stamp rotation and before the save.
        (_preparations ??= []).Add(preparation);
    }

    #endregion
}
