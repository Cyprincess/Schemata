using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Category", "Integration")]
public class UnitOfWorkShould : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShareWriteTransaction_UsesOwnerCommitOrRollback(bool commit) {
        var (students, courses, _, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            await using var transaction = students.Begin();
            courses.Join(transaction);
            courses.Join(transaction);
            await students.AddAsync(new() { Uid = Guid.NewGuid(), Name = "shared-owner", FullName = "Owner", Age = 20, Grade = 1 });
            await courses.AddAsync(new() { Uid = Guid.NewGuid(), Name = "shared-child", Title = "Child", Credits = 3 });
            await Assert.ThrowsAsync<InvalidOperationException>(() => courses.CommitAsync());
            if (commit) await transaction.CommitAsync();
            else await transaction.RollbackAsync();
        }

        var (verifyStudents, studentScope) = _fixture.CreateScopeWithRepository();
        using (studentScope) {
            Assert.Equal(commit ? 1 : 0, await verifyStudents.CountAsync(q => q.Where(s => s.Name == "shared-owner")));
        }
        var (verifyCourses, courseScope) = _fixture.CreateScopeWithCourseRepository();
        using (courseScope) {
            Assert.Equal(commit ? 1 : 0, await verifyCourses.CountAsync(q => q.Where(c => c.Name == "shared-child")));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Begin_PreservesExternalCommitOwnership() {
        var (students, courses, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);
            courses.Join(transaction);
            await courses.AddAsync(new() { Uid = Guid.NewGuid(), Name = "external-child", Title = "External", Credits = 2 });
            await Assert.ThrowsAsync<InvalidOperationException>(() => students.CommitAsync());
            await transaction.RollbackAsync();
            Assert.Throws<InvalidOperationException>(() => students.Begin());
        }
        var (verify, verifyScope) = _fixture.CreateScopeWithCourseRepository();
        using (verifyScope) {
            Assert.Equal(0, await verify.CountAsync(q => q.Where(c => c.Name == "external-child")));
        }
    }

    [Fact]
    public async Task CommitAsync_CommitsMultipleOperations() {
        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();
                repo.Join(uow);
                await repo.AddAsync(new() {
                                        Uid      = Guid.NewGuid(),
                                        FullName = "UoW-Alice",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "uow-alice",
                                    });
                await repo.AddAsync(new() {
                                        Uid      = Guid.NewGuid(),
                                        FullName = "UoW-Bob",
                                        Age      = 19,
                                        Grade    = 2,
                                        Name     = "uow-bob",
                                    });
                await uow.CommitAsync();
            }
        }

        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var count = await repo.CountAsync(q => q.Where(s => s.Name!.StartsWith("uow-")));
                Assert.Equal(2, count);
            }
        }
    }

    [Fact]
    public async Task RollbackAsync_RollsBackChanges() {
        var rolledBack = 0;
        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();
                repo.Join(uow);
                uow.AddRollbackSink(() => rolledBack++);
                await repo.AddAsync(new() {
                                        Uid      = Guid.NewGuid(),
                                        FullName = "Rollback-Alice",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "rollback-alice",
                                    });
                await uow.RollbackAsync();
            }
        }

        Assert.Equal(1, rolledBack);

        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var found = await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "rollback-alice"));
                Assert.Null(found);
            }
        }
    }

    [Fact]
    public async Task Dispose_WithoutCommit_RollsBack() {
        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();
                repo.Join(uow);
                await repo.AddAsync(new() {
                                        Uid      = Guid.NewGuid(),
                                        FullName = "Dispose-Alice",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "dispose-alice",
                                    });
                // Scope disposal rolls back the enlisted unit of work.
            }
        }

        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var found = await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "dispose-alice"));
                Assert.Null(found);
            }
        }
    }

    [Fact]
    public async Task CommitAsync_ThrowsWhenRepositoryIsEnlisted() {
        var (repo, _, uow, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            repo.Join(uow);
            await repo.AddAsync(new() {
                                    Uid      = Guid.NewGuid(),
                                    FullName = "Enlisted",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "enlisted",
                                });
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await repo.CommitAsync());
            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task CrossRepository_SharesTransaction() {
        {
            var (studentRepo, courseRepo, uow, scope) = _fixture.CreateScopeWithUoW();
            using (scope) {
                studentRepo.Join(uow);
                courseRepo.Join(uow);
                await studentRepo.AddAsync(new() {
                                               Uid      = Guid.NewGuid(),
                                               FullName = "Cross-Alice",
                                               Age      = 18,
                                               Grade    = 1,
                                               Name     = "cross-alice",
                                           });
                await courseRepo.AddAsync(new() {
                                              Uid     = Guid.NewGuid(),
                                              Title   = "Cross-Course",
                                              Credits = 3,
                                              Name    = "cross-course",
                                          });
                await uow.CommitAsync();
            }
        }

        {
            var (studentRepo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var student = await studentRepo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "cross-alice"));
                Assert.NotNull(student);
            }
        }

        {
            var (courseRepo, scope) = _fixture.CreateScopeWithCourseRepository();
            using (scope) {
                var course = await courseRepo.FirstOrDefaultAsync(q => q.Where(c => c.Name == "cross-course"));
                Assert.NotNull(course);
            }
        }
    }

    [Fact]
    public async Task Standalone_ReadsSeeOwnUncommittedWrites() {
        // LinqToDB's standalone path executes mutations immediately inside the lazy
        // transaction, so subsequent reads on the same repository observe the
        // pending row (read-your-own-writes within the active transaction).
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repo.AddAsync(new() {
                                    Uid      = Guid.NewGuid(),
                                    FullName = "Self-Read",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "self-read",
                                });

            var foundBefore = await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "self-read"));
            Assert.NotNull(foundBefore);

            await repo.CommitAsync();

            var foundAfter = await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "self-read"));
            Assert.NotNull(foundAfter);
        }
    }

    [Fact]
    public async Task Join_AfterUncommittedWork_ThrowsInvalidOperation() {
        var (repo, _, uow, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            await repo.AddAsync(new() {
                                    Uid      = Guid.NewGuid(),
                                    FullName = "Uncommitted",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "uncommitted-join",
                                });

            Assert.Throws<InvalidOperationException>(() => repo.Join(uow));

            await repo.CommitAsync();
        }
    }

    [Fact]
    public async Task Read_ThenJoin_RebindsTableToUnitOfWorkContext() {
        var (repo, _, uow, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            // The first read caches the table against the repository's standalone context.
            await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "rebind"));

            // Joining disposes that context; the cached table must be dropped so subsequent reads
            // bind to the unit of work's connection.
            repo.Join(uow);
            await repo.AddAsync(new() {
                                    Uid      = Guid.NewGuid(),
                                    FullName = "Rebind",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "rebind",
                                });

            var found = await repo.FirstOrDefaultAsync(q => q.Where(s => s.Name == "rebind"));
            Assert.NotNull(found);

            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task CommitAsync_Twice_IsANoOpOnItsOwnUnitOfWork() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repo.AddAsync(new() {
                                    Uid      = Guid.NewGuid(),
                                    FullName = "Double-Commit",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "double-commit",
                                });
            await repo.CommitAsync();
            await repo.CommitAsync();

            Assert.Equal(1, await repo.CountAsync(q => q.Where(s => s.Name == "double-commit")));
        }
    }

    [Fact]
    public async Task WriteAfterCommit_StagesIntoAFreshUnitOfWork() {
        {
            var (repo, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                await repo.AddAsync(new() {
                                        Uid      = Guid.NewGuid(),
                                        FullName = "Before-Commit",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "before-commit",
                                    });
                await repo.CommitAsync();

                // The repository reopened its own unit of work, so the second write stages into a new
                // one and stays uncommitted until its own CommitAsync.
                await repo.AddAsync(new() {
                    Uid      = Guid.NewGuid(),
                    FullName = "After-Commit",
                    Age      = 1,
                    Grade    = 1,
                    Name     = "after-commit-canary",
                });
            }
        }

        {
            var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
            using (verifyScope) {
                Assert.Equal(1, await verifier.CountAsync(q => q.Where(s => s.Name == "before-commit")));
                var found = await verifier.FirstOrDefaultAsync(q => q.Where(s => s.Name == "after-commit-canary"));
                Assert.Null(found);
            }
        }
    }

    [Fact]
    public async Task CommitAsync_AfterCompleted_ThrowsInvalidOperation() {
        var (_, _, uow, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            await uow.CommitAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.CommitAsync());
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task JoinedPureRead_CommitCompletesEnlistment_AndRejectsFurtherUse() {
        var (students, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);

            // Pure read on the joined repository: no write stages, so no type-level committed
            // notification is enlisted, but the outer commit must still complete the enlistment.
            _ = await students.CountAsync(q => q);

            await transaction.CommitAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await students.CountAsync(q => q));
            Assert.Throws<InvalidOperationException>(() => students.Begin());
        }

        // A fresh scope resolves a repository that reads normally.
        var (fresh, freshScope) = _fixture.CreateScopeWithRepository();
        using (freshScope) {
            _ = await fresh.CountAsync(q => q);
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task SavePreparation_RunsAtRegistration_ProjectionPersists() {
        var (seed, seedScope) = _fixture.CreateScopeWithRepository();
        using (seedScope) {
            await seed.AddAsync(new() { FullName = "Prep Target", Age = 1, Grade = 1, Name = "prep-target" });
            await seed.CommitAsync();
        }

        var original = Guid.Empty;
        var observed = Guid.Empty;
        var ran      = false;
        var (students, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);
            var entity = await students.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-target"));
            Assert.NotNull(entity);
            original = entity.Timestamp;

            entity.Age = 2;
            await students.UpdateAsync(entity);

            // Immediate-execution provider: the staged write already ran inside the transaction,
            // so the preparation executes synchronously at registration and observes the final
            // stamp; the dependent write below persists the projected value.
            transaction.AddSavePreparation(() => {
                ran           = true;
                observed      = entity.Timestamp;
                entity.Grade  = 9;
            });
            Assert.True(ran);
            Assert.NotEqual(original, observed);

            await students.UpdateAsync(entity);
            await transaction.CommitAsync();
        }

        var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
        using (verifyScope) {
            var persisted = await verifier.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-target"));
            Assert.NotNull(persisted);
            Assert.Equal(2, persisted.Age);
            Assert.Equal(9, persisted.Grade);
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task SavePreparation_Throws_RegistrationFails_DisposalRollsBack() {
        var (seed, seedScope) = _fixture.CreateScopeWithRepository();
        using (seedScope) {
            await seed.AddAsync(new() { FullName = "Prep Fail", Age = 1, Grade = 1, Name = "prep-fail" });
            await seed.CommitAsync();
        }

        var (students, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);
            var entity = await students.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-fail"));
            Assert.NotNull(entity);

            entity.Age = 3;
            await students.UpdateAsync(entity);

            // The preparation runs synchronously at registration, so the failure surfaces here;
            // disposing the uncommitted unit of work rolls the staged update back.
            Assert.Throws<InvalidOperationException>(
                () => transaction.AddSavePreparation(() => throw new InvalidOperationException("projection failed")));
        }

        var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
        using (verifyScope) {
            var persisted = await verifier.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-fail"));
            Assert.NotNull(persisted);
            Assert.Equal(1, persisted.Age);
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task SavePreparation_AfterCompleted_ThrowsInvalidOperation() {
        var (_, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            await transaction.CommitAsync();
            Assert.Throws<InvalidOperationException>(() => transaction.AddSavePreparation(() => { }));
        }
    }

    [Fact]
    public void Context_RetriesInitialization_AfterFactoryFailure() {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var calls = 0;
        using var uow = new LinqToDbUnitOfWork<TestDataConnection>(
            () => {
                if (++calls == 1) {
                    throw new InvalidOperationException("connection construction failed");
                }

                return new TestDataConnection(new DataOptions().UseSQLite("Data Source=:memory:"));
            },
            provider);

        Assert.Throws<InvalidOperationException>(() => _ = uow.Context);

        var context = uow.Context;

        Assert.Same(context, uow.Context);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Context_NeverExposesNonTransactionalContext_WhenBeginTransactionFails() {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var path    = Path.Combine(Path.GetTempPath(), "schemata-uow-missing", $"{Guid.NewGuid():n}", "data.db");
        var options = new DataOptions().UseSQLite($"Data Source={path}");

        var creations = 0;
        using var uow = new LinqToDbUnitOfWork<TestDataConnection>(
            () => {
                creations++;
                return new TestDataConnection(options);
            },
            provider);

        Assert.ThrowsAny<DbException>(() => _ = uow.Context);
        Assert.ThrowsAny<DbException>(() => _ = uow.Context);
        Assert.Equal(2, creations);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_FromADifferentSource_Fails_AndKeepsTheRepositoryUsable() {
        var (students, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var otherPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():n}.db");
            try {
                using var root = new ServiceCollection().BuildServiceProvider();
                using var other = new LinqToDbUnitOfWork<TestDataConnection>(
                    () => new TestDataConnection(new DataOptions().UseSQLite($"Data Source={otherPath};Pooling=False")),
                    root);

                var error = Assert.Throws<InvalidOperationException>(() => students.Join(other));
                Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);

                await students.AddAsync(new() { Uid = Guid.NewGuid(), Name = "survivor", FullName = "Survivor", Age = 1, Grade = 1 });
                await students.CommitAsync();
                Assert.Equal(1, await students.CountAsync(q => q.Where(s => s.Name == "survivor")));
            } finally {
                File.Delete(otherPath);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_WithADifferentBinding_OnTheSameSource_Fails() {
        var (students, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var factory = scope.ServiceProvider.GetRequiredService<Func<TestDataConnection>>();

            var bound = new ServiceCollection();
            bound.AddSingleton(new RepositoryBinding("other-binding"));
            using var boundRoot = bound.BuildServiceProvider();

            using var transaction = new LinqToDbUnitOfWork<TestDataConnection>(factory, boundRoot);

            var error = Assert.Throws<InvalidOperationException>(() => students.Join(transaction));
            Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(0, await students.CountAsync(q => q));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_WhenTheConnectionCreationFails_KeepsTheRepositoryUsable() {
        var (students, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            using var root = new ServiceCollection().BuildServiceProvider();
            using var transaction = new LinqToDbUnitOfWork<TestDataConnection>(
                () => throw new InvalidOperationException("connection construction failed"),
                root);

            Assert.Throws<InvalidOperationException>(() => students.Join(transaction));

            await students.AddAsync(new() { Uid = Guid.NewGuid(), Name = "after-fail", FullName = "After Fail", Age = 2, Grade = 1 });
            await students.CommitAsync();
            Assert.Equal(1, await students.CountAsync(q => q.Where(s => s.Name == "after-fail")));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task LazyRepository_Join_Does_Not_Create_Idle_Connection() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-l2db-lazy-{Guid.NewGuid():n}.db");
        try {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(schema);
            using (var init = new TestDataConnection(options)) {
                init.CreateTable<Student>();
            }

            var creations = 0;
            var services  = new ServiceCollection();
            services.AddScoped<Func<TestDataConnection>>(_ => () => {
                creations++;
                return new(options);
            });
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();
            services.AddScoped<IUnitOfWork<TestDataConnection>, LinqToDbUnitOfWork<TestDataConnection>>();

            await using var root = services.BuildServiceProvider();
            await using (var scope = root.CreateAsyncScope()) {
                await using var repo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();
                await using var uow  = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();
                Assert.Equal(0, creations);

                repo.Join(uow);
                Assert.Equal(1, creations);

                await repo.AddAsync(new() { Uid = Guid.NewGuid(), Name = "lazy-join", FullName = "Lazy Join", Age = 18, Grade = 1 });
                await uow.CommitAsync();
                Assert.Equal(1, creations);
            }

            await using (var unusedScope = root.CreateAsyncScope()) {
                await using var unused = unusedScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            }
            Assert.Equal(1, creations);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task RemoveAsync_And_RemoveRangeAsync_Classify_Transient_Conflict_As_Aborted() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-l2db-delete-conflict-{Guid.NewGuid():n}.db");
        try {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var connectionString = $"Data Source={path};Pooling=False";
            var initOptions      = new DataOptions().UseSQLite(connectionString).UseMappingSchema(schema);
            var seeded           = new Student { Uid = Guid.NewGuid(), Name = "locked", FullName = "Locked Row", Age = 20, Grade = 1 };
            using (var init = new TestDataConnection(initOptions)) {
                init.CreateTable<Student>();
                init.Insert(seeded);
            }

            var faultOptions = new DataOptions()
                .UseSQLite(connectionString)
                .UseMappingSchema(schema)
                .UseConnectionFactory(_ => new BusyOnDeleteConnection(connectionString));

            var services = new ServiceCollection();
            services.AddScoped<Func<TestDataConnection>>(_ => () => new(faultOptions));
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();

            await using var root = services.BuildServiceProvider();

            await using (var scope1 = root.CreateAsyncScope()) {
                await using var repo = scope1.ServiceProvider.GetRequiredService<IRepository<Student>>();
                await Assert.ThrowsAsync<AbortedException>(() => repo.RemoveAsync(seeded, default, new MutationOptions(IgnoreSoftDelete: true)));
            }

            await using (var scope2 = root.CreateAsyncScope()) {
                await using var repo = scope2.ServiceProvider.GetRequiredService<IRepository<Student>>();
                var ex = await Assert.ThrowsAsync<AbortedException>(() => repo.RemoveRangeAsync([seeded], default, new MutationOptions(IgnoreSoftDelete: true)));
                Assert.IsNotType<AbortedException>(ex.InnerException);
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    private sealed class BusyOnDeleteConnection(string connectionString) : DbConnection
    {
        private readonly SqliteConnection _inner = new(connectionString);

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

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => _inner.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand()
            => new BusyOnDeleteCommand(_inner.CreateCommand(), this);

        protected override void Dispose(bool disposing) {
            if (disposing) {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class BusyOnDeleteCommand(DbCommand inner, DbConnection connection) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        protected override DbConnection? DbConnection { get => connection; set { } }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
        public override void Cancel() => inner.Cancel();
        public override object? ExecuteScalar() => inner.ExecuteScalar();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);

        public override int ExecuteNonQuery() {
            ThrowIfDelete();
            return inner.ExecuteNonQuery();
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) {
            ThrowIfDelete();
            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        private void ThrowIfDelete() {
            if (CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)) {
                throw new SqliteException("database is locked", 5);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LazyRepository_Rejects_PostDisposal_Access_Without_Creating_Connection(bool asyncDispose) {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-l2db-disposed-{Guid.NewGuid():n}.db");
        try {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options   = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(schema);
            var creations = 0;
            var services  = new ServiceCollection();
            services.AddScoped<Func<TestDataConnection>>(_ => () => {
                creations++;
                return new(options);
            });
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();

            await using var root  = services.BuildServiceProvider();
            await using var scope = root.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();

            if (asyncDispose) {
                await repo.DisposeAsync();
            } else {
                repo.Dispose();
            }

            Assert.Throws<ObjectDisposedException>(() => _ = ((IRepositorySource)repo).SourceKey);
            Assert.Throws<ObjectDisposedException>(() => repo.Begin());
            using var otherUow = new LinqToDbUnitOfWork<TestDataConnection>(() => new(options), scope.ServiceProvider);
            Assert.Throws<ObjectDisposedException>(() => repo.Join(otherUow));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.AddAsync(new() { Uid = Guid.NewGuid(), FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.UpdateAsync(new() { Uid = Guid.NewGuid(), FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.RemoveAsync(new() { Uid = Guid.NewGuid(), FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            Assert.Equal(0, creations);
        } finally {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task LazyRepository_Join_With_Equivalent_NonIdentical_Factories_Does_Not_Create_Idle_Connection() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-l2db-equiv-{Guid.NewGuid():n}.db");
        try {
            var repoCounter = new CreationCounter();
            var uowCounter  = new CreationCounter();

            var repoServices = new ServiceCollection();
            repoServices.AddSingleton(repoCounter);
            new SchemataRepositoryBuilder(repoServices)
                .UseLinqToDb<CountedDataConnection, CountedDataConnection>((_, opts) => opts.UseSQLite($"Data Source={path};Pooling=False"),
                    ServiceLifetime.Transient, ServiceLifetime.Singleton);
            repoServices.AddRepository<Student, LinqToDbRepository<CountedDataConnection, Student>>();

            var uowServices = new ServiceCollection();
            uowServices.AddSingleton(uowCounter);
            new SchemataRepositoryBuilder(uowServices)
                .UseLinqToDb<CountedDataConnection, CountedDataConnection>((_, opts) => opts.UseSQLite($"Data Source={path};Pooling=False"),
                    ServiceLifetime.Transient, ServiceLifetime.Singleton);
            uowServices.AddScoped<IUnitOfWork<CountedDataConnection>, LinqToDbUnitOfWork<CountedDataConnection>>();

            await using var repoRoot = repoServices.BuildServiceProvider();
            await using var uowRoot  = uowServices.BuildServiceProvider();
            using (var init = uowRoot.GetRequiredService<Func<CountedDataConnection>>()()) {
                init.CreateTable<Student>();
            }
            uowCounter.Count = 0;

            await using var repoScope = repoRoot.CreateAsyncScope();
            await using var uowScope  = uowRoot.CreateAsyncScope();
            await using var repo      = repoScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            await using var uow       = uowScope.ServiceProvider.GetRequiredService<IUnitOfWork<CountedDataConnection>>();

            repo.Join(uow);
            Assert.Equal(0, repoCounter.Count);
            Assert.Equal(1, uowCounter.Count);

            await repo.AddAsync(new() { Uid = Guid.NewGuid(), Name = "equiv-join", FullName = "Equiv Join", Age = 19, Grade = 1 });
            await uow.CommitAsync();
            Assert.Equal(0, repoCounter.Count);
            Assert.Equal(1, uowCounter.Count);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_With_Factory_For_Different_Db_Under_Same_Ambient_ServiceProvider_Is_Rejected() {
        var pathA = Path.Combine(Path.GetTempPath(), $"schemata-l2db-dba-{Guid.NewGuid():n}.db");
        var pathB = Path.Combine(Path.GetTempPath(), $"schemata-l2db-dbb-{Guid.NewGuid():n}.db");
        try {
            var servicesA = new ServiceCollection();
            new SchemataRepositoryBuilder(servicesA)
                .UseLinqToDb<TestDataConnection, TestDataConnection>((_, opts) => opts.UseSQLite($"Data Source={pathA};Pooling=False"));
            servicesA.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();

            var optionsB = new DataOptions().UseSQLite($"Data Source={pathB};Pooling=False");

            await using var rootA  = servicesA.BuildServiceProvider();
            await using var scopeA = rootA.CreateAsyncScope();
            await using var repoA  = scopeA.ServiceProvider.GetRequiredService<IRepository<Student>>();

            // UoW factory targets DB B while receiving ambient SP A (whose DataOptions point to DB A).
            await using var uowB = new LinqToDbUnitOfWork<TestDataConnection>(() => new(optionsB), scopeA.ServiceProvider);

            var error = Assert.Throws<InvalidOperationException>(() => repoA.Join(uowB));
            Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(pathA)) {
                File.Delete(pathA);
            }
            if (File.Exists(pathB)) {
                File.Delete(pathB);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_With_Transient_DataOptions_Alternating_Databases_Is_Rejected() {
        var pathA = Path.Combine(Path.GetTempPath(), $"schemata-l2db-trans-a-{Guid.NewGuid():n}.db");
        var pathB = Path.Combine(Path.GetTempPath(), $"schemata-l2db-trans-b-{Guid.NewGuid():n}.db");
        try {
            var call = 0;
            var services = new ServiceCollection();
            services.AddTransient<DataOptions>(_ => {
                var n = Interlocked.Increment(ref call);
                var p = n % 2 == 1 ? pathA : pathB;
                return new DataOptions().UseSQLite($"Data Source={p};Pooling=False");
            });
            new SchemataRepositoryBuilder(services)
                .UseLinqToDb<TestDataConnection, TestDataConnection>(
                    (_, opts) => opts,
                    ServiceLifetime.Transient,
                    ServiceLifetime.Transient);
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();
            services.AddScoped<IUnitOfWork<TestDataConnection>, LinqToDbUnitOfWork<TestDataConnection>>();

            await using var root = services.BuildServiceProvider();

            // Each factory invocation picks up alternating DB A / DB B transient DataOptions.
            await using var scopeA = root.CreateAsyncScope();
            await using var scopeB = root.CreateAsyncScope();
            await using var repo   = scopeA.ServiceProvider.GetRequiredService<IRepository<Student>>();
            await using var uow    = scopeB.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();

            var error = Assert.Throws<InvalidOperationException>(() => repo.Join(uow));
            Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(pathA)) {
                File.Delete(pathA);
            }
            if (File.Exists(pathB)) {
                File.Delete(pathB);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_SameScope_With_Transient_DataOptions_Alternating_Databases_Is_Rejected() {
        var pathA = Path.Combine(Path.GetTempPath(), $"schemata-l2db-same-scope-a-{Guid.NewGuid():n}.db");
        var pathB = Path.Combine(Path.GetTempPath(), $"schemata-l2db-same-scope-b-{Guid.NewGuid():n}.db");
        try {
            var call     = 0;
            var services = new ServiceCollection();
            services.AddTransient<DataOptions>(_ => {
                var n = Interlocked.Increment(ref call);
                var p = n % 2 == 1 ? pathA : pathB;
                return new DataOptions().UseSQLite($"Data Source={p};Pooling=False");
            });
            new SchemataRepositoryBuilder(services)
                .UseLinqToDb<TestDataConnection, TestDataConnection>(
                    (_, opts) => opts,
                    ServiceLifetime.Scoped,
                    ServiceLifetime.Transient);
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();
            services.AddScoped<IUnitOfWork<TestDataConnection>, LinqToDbUnitOfWork<TestDataConnection>>();

            await using var root  = services.BuildServiceProvider();
            await using var scope = root.CreateAsyncScope();
            await using var repo  = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            await using var uow   = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDataConnection>>();

            var error = Assert.Throws<InvalidOperationException>(() => repo.Join(uow));
            Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(pathA)) {
                File.Delete(pathA);
            }
            if (File.Exists(pathB)) {
                File.Delete(pathB);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Begin_With_Transient_DataOptions_Alternating_Databases_Disposes_Failed_Uow_Without_Lock_Contention() {
        var pathA = Path.Combine(Path.GetTempPath(), $"schemata-l2db-begin-fail-a-{Guid.NewGuid():n}.db");
        var pathB = Path.Combine(Path.GetTempPath(), $"schemata-l2db-begin-fail-b-{Guid.NewGuid():n}.db");
        try {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            foreach (var p in new[] { pathA, pathB }) {
                using var init = new TestDataConnection(new DataOptions().UseSQLite($"Data Source={p};Pooling=False").UseMappingSchema(schema));
                init.CreateTable<Student>();
            }

            var call     = 0;
            var services = new ServiceCollection();
            services.AddTransient<DataOptions>(_ => {
                var n = Interlocked.Increment(ref call);
                var p = n switch {
                    1 => pathA,
                    2 => pathB,
                    _ => pathA,
                };
                return new DataOptions().UseSQLite($"Data Source={p};Pooling=False").UseMappingSchema(schema);
            });
            new SchemataRepositoryBuilder(services)
                .UseLinqToDb<TestDataConnection, TestDataConnection>(
                    (_, opts) => opts,
                    ServiceLifetime.Scoped,
                    ServiceLifetime.Transient);
            services.AddRepository<Student, LinqToDbRepository<TestDataConnection, Student>>();

            await using var root = services.BuildServiceProvider();
            await using (var scope = root.CreateAsyncScope()) {
                await using var repo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();

                var error = Assert.Throws<InvalidOperationException>(() => repo.Begin());
                Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);

                await using var verifyScope = root.CreateAsyncScope();
                await using var verifyRepo  = verifyScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
                await verifyRepo.AddAsync(new() { Uid = Guid.NewGuid(), Name = "after-begin-fail", FullName = "After Begin Fail", Age = 21, Grade = 2 });
                await verifyRepo.CommitAsync();
                Assert.Equal(1, await verifyRepo.CountAsync(q => q.Where(s => s.Name == "after-begin-fail")));
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(pathA)) {
                File.Delete(pathA);
            }
            if (File.Exists(pathB)) {
                File.Delete(pathB);
            }
        }
    }

    public sealed class CreationCounter
    {
        public int Count { get; set; }
    }

    public sealed class CountedDataConnection : TestDataConnection
    {
        public CountedDataConnection(DataOptions options, CreationCounter counter) : base(options) {
            counter.Count++;
        }
    }
}
