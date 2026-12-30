using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Entities;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;

namespace Schemata.Tests.Shared;

internal static class LinqToDbCommitFaultFixture
{
    internal class FaultContext(DataOptions options) : DataConnection(options);

    [System.ComponentModel.DataAnnotations.Schema.Table("FaultRows")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    [CanonicalName("faultRows/{row}")]
    internal sealed class FaultRow : IIdentifier, ICanonicalName
    {
        public Guid Uid { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? FullName { get; set; }
        public int Age { get; set; }
        public int Grade { get; set; }
    }

    internal sealed class FaultSettings
    {
        public bool FailCommitAfterSave { get; set; }
        public bool FailRollback        { get; set; }
        public bool FailDispose         { get; set; }

        public List<string> Events { get; } = [];
    }

    internal sealed class LostAcknowledgementException : Exception
    {
    }

    internal sealed class CleanupException(string message) : Exception(message)
    {
    }

    private sealed class FaultConnection(string connectionString, FaultSettings settings) : DbConnection
    {
        private readonly SqliteConnection _inner = new(connectionString);
        private bool _hadTransaction;

        internal SqliteConnection Inner => _inner;

        [AllowNull]
        public override string ConnectionString { get => _inner.ConnectionString; set => _inner.ConnectionString = value; }
        public override string Database => _inner.Database;
        public override string DataSource => _inner.DataSource;
        public override string ServerVersion => _inner.ServerVersion;
        public override ConnectionState State => _inner.State;

        public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);
        public override void Close() => _inner.Close();
        public override void Open() => _inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => _inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) {
            _hadTransaction = true;
            return new FaultDbTransaction(this, (SqliteTransaction)_inner.BeginTransaction(isolationLevel), settings);
        }

        protected override DbCommand CreateDbCommand() => new FaultDbCommand(_inner.CreateCommand());

        protected override void Dispose(bool disposing) {
            if (disposing) {
                _inner.Dispose();
                if (_hadTransaction && settings.FailDispose && !settings.Events.Contains("dispose")) {
                    settings.Events.Add("dispose");
                    base.Dispose(disposing);
                    throw new CleanupException("dispose failed");
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync() {
            await _inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FaultDbCommand(SqliteCommand inner) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }

        protected override DbConnection? DbConnection
        {
            get => inner.Connection;
            set => inner.Connection = value switch {
                FaultConnection connection => connection.Inner,
                SqliteConnection connection => connection,
                null => null,
                _ => throw new ArgumentException("Unsupported connection type.", nameof(value)),
            };
        }

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = value switch {
                FaultDbTransaction transaction => transaction.Inner,
                SqliteTransaction transaction => transaction,
                null => null,
                _ => throw new ArgumentException("Unsupported transaction type.", nameof(value)),
            };
        }

        public override void Cancel() => inner.Cancel();
        public override int ExecuteNonQuery() => inner.ExecuteNonQuery();
        public override object? ExecuteScalar() => inner.ExecuteScalar();
        public override void Prepare() => inner.Prepare();
        public override Task PrepareAsync(CancellationToken cancellationToken = default) => inner.PrepareAsync(cancellationToken);
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) => inner.ExecuteNonQueryAsync(cancellationToken);
        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) => inner.ExecuteScalarAsync(cancellationToken);

        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        ) {
            return await inner.ExecuteReaderAsync(behavior, cancellationToken);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync() {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FaultDbTransaction(
        FaultConnection   owner,
        SqliteTransaction inner,
        FaultSettings     settings) : DbTransaction
    {
        private bool _disposed;

        internal SqliteTransaction Inner => inner;

        protected override DbConnection DbConnection => owner;
        public override IsolationLevel IsolationLevel => inner.IsolationLevel;

        public override void Commit() {
            settings.Events.Add("commit");
            inner.Commit();
            ThrowLostAcknowledgement();
        }

        public override async Task CommitAsync(CancellationToken cancellationToken = default) {
            settings.Events.Add("commit");
            await inner.CommitAsync(cancellationToken);
            ThrowLostAcknowledgement();
        }

        public override void Rollback() {
            settings.Events.Add("rollback");
            if (settings.FailRollback) {
                throw new CleanupException("rollback failed");
            }

            inner.Rollback();
        }

        public override async Task RollbackAsync(CancellationToken cancellationToken = default) {
            settings.Events.Add("rollback");
            if (settings.FailRollback) {
                throw new CleanupException("rollback failed");
            }

            await inner.RollbackAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                DisposeTransaction();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() {
            try {
                DisposeTransaction();
                GC.SuppressFinalize(this);
                return ValueTask.CompletedTask;
            } catch (Exception ex) {
                return ValueTask.FromException(ex);
            }
        }

        private void ThrowLostAcknowledgement() {
            if (settings.FailCommitAfterSave) {
                throw new LostAcknowledgementException();
            }
        }

        private void DisposeTransaction() {
            if (_disposed) {
                return;
            }

            _disposed = true;
            inner.Dispose();
        }
    }

    private sealed class FaultDataConnection(DataOptions options, FaultSettings settings) : FaultContext(options)
    {
        public override void DisposeTransaction() {
            settings.Events.Add("dispose");
            if (settings.FailDispose) {
                throw new CleanupException("dispose failed");
            }

            base.DisposeTransaction();
        }

        public override Task DisposeTransactionAsync() {
            settings.Events.Add("dispose");
            if (settings.FailDispose) {
                throw new CleanupException("dispose failed");
            }

            return base.DisposeTransactionAsync();
        }

    }

    internal sealed class FaultFixture : IDisposable
    {
        private readonly string          _path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():n}.db");
        private readonly DataOptions     _readOptions;
        private readonly ServiceProvider _root;

        public FaultFixture(FaultSettings settings) {
            Settings = settings;
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());

            var connectionString = $"Data Source={_path};Pooling=False";
            var faultOptions = new DataOptions()
                .UseSQLite(connectionString)
                .UseMappingSchema(schema)
                .UseConnectionFactory(_ => new FaultConnection(connectionString, Settings));
            _readOptions = new DataOptions().UseSQLite(connectionString).UseMappingSchema(schema);

            var services = new ServiceCollection();
            services.TryAddScoped<FaultContext>(_ => new FaultDataConnection(faultOptions, Settings));
            services.TryAddSingleton<Func<FaultContext>>(_ => () => new FaultDataConnection(faultOptions, Settings));
            services.AddRepository<FaultRow, LinqToDbRepository<FaultContext, FaultRow>>();
            services.AddScoped<IUnitOfWork<FaultContext>, LinqToDbUnitOfWork<FaultContext>>();
            _root = services.BuildServiceProvider();

            using var scope      = _root.CreateScope();
            using var connection = scope.ServiceProvider.GetRequiredService<FaultContext>();
            connection.CreateTable<FaultRow>();
        }

        public FaultSettings Settings { get; }

        public (IRepository<FaultRow> Repository, IUnitOfWork<FaultContext> Unit, IServiceScope Scope) CreateScope() {
            var scope = _root.CreateScope();
            return (
                scope.ServiceProvider.GetRequiredService<IRepository<FaultRow>>(),
                scope.ServiceProvider.GetRequiredService<IUnitOfWork<FaultContext>>(),
                scope);
        }

        public async Task<int> FreshCountAsync(string name) {
            await using var connection = new FaultContext(_readOptions);
            return await connection.GetTable<FaultRow>().CountAsync(s => s.Name == name);
        }

        public void Dispose() {
            _root.Dispose();
            File.Delete(_path);
        }
    }
}
