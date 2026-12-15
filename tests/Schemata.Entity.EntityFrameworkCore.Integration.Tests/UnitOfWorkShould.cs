using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests;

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
            await students.AddAsync(new() { Name = "shared-owner", FullName = "Owner", Age = 20, Grade = 1 });
            await courses.AddAsync(new() { Name = "shared-child", Title = "Child", Credits = 3 });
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
            await courses.AddAsync(new() { Name = "external-child", Title = "External", Credits = 2 });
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
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();
                repo.Join(uow);
                await repo.AddAsync(new() {
                                        FullName = "UoW-Alice",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "uow-alice",
                                    });
                await repo.AddAsync(new() {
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
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();
                repo.Join(uow);
                uow.AddRollbackSink(() => rolledBack++);
                await repo.AddAsync(new() {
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
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();
                repo.Join(uow);
                await repo.AddAsync(new() {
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
                                               FullName = "Cross-Alice",
                                               Age      = 18,
                                               Grade    = 1,
                                               Name     = "cross-alice",
                                           });
                await courseRepo.AddAsync(new() {
                                              Title = "Cross-Course", Credits = 3, Name = "cross-course",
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
    public async Task Join_AfterUncommittedWork_ThrowsInvalidOperation() {
        var (repo, _, uow, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            await repo.AddAsync(new() {
                                    FullName = "Uncommitted",
                                    Age      = 18,
                                    Grade    = 1,
                                    Name     = "uncommitted-join",
                                });

            Assert.Throws<InvalidOperationException>(() => repo.Join(uow));

            // The first AddAsync enlisted an implicit unit of work; its standalone commit
            // persists the staged work.
            await repo.CommitAsync();
        }
    }

    [Fact]
    public async Task CommitAsync_Twice_IsANoOpOnItsOwnUnitOfWork() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repo.AddAsync(new() {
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
                                        FullName = "Before-Commit",
                                        Age      = 18,
                                        Grade    = 1,
                                        Name     = "before-commit",
                                    });
                await repo.CommitAsync();

                // The repository reopened its own unit of work, so the second write stages into a new
                // one and stays uncommitted until its own CommitAsync.
                await repo.AddAsync(new() {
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
    public async Task ReopenItsOwnUnitOfWork_AfterCommit() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repo.AddAsync(new() { FullName = "Reopen-A", Age = 20, Grade = 1, Name = "reopen-a" });
            await repo.CommitAsync();

            await repo.AddAsync(new() { FullName = "Reopen-B", Age = 21, Grade = 2, Name = "reopen-b" });
            await repo.CommitAsync();
        }

        var (verify, verifyScope) = _fixture.CreateScopeWithRepository();
        using (verifyScope) {
            Assert.Equal(2, await verify.CountAsync(q => q.Where(s => s.Name!.StartsWith("reopen-"))));
        }
    }

    [Fact]
    public async Task KeepReadsWorking_BetweenACommitAndTheNextWrite() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repo.AddAsync(new() { FullName = "Between-A", Age = 20, Grade = 1, Name = "between-a" });
            await repo.CommitAsync();

            Assert.Equal(1, await repo.CountAsync(q => q.Where(s => s.Name == "between-a")));

            await repo.AddAsync(new() { FullName = "Between-B", Age = 21, Grade = 2, Name = "between-b" });
            await repo.CommitAsync();

            Assert.Equal(2, await repo.CountAsync(q => q.Where(s => s.Name!.StartsWith("between-"))));
        }
    }

    [Fact]
    public async Task NotReopenACallerSuppliedUnitOfWork_AfterItCommits() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await using var uow = repo.Begin();
            await repo.AddAsync(new() { FullName = "Joined-A", Age = 20, Grade = 1, Name = "joined-a" });
            await uow.CommitAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await repo.AddAsync(new() { FullName = "Joined-B", Age = 21, Grade = 2, Name = "joined-b" }));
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
    public async Task SavePreparation_ObservesRotatedStamp_AndProjectionPersists() {
        var (seed, seedScope) = _fixture.CreateScopeWithRepository();
        using (seedScope) {
            await seed.AddAsync(new() { FullName = "Prep Target", Age = 1, Grade = 1, Name = "prep-target" });
            await seed.CommitAsync();
        }

        var original = Guid.Empty;
        var observed = Guid.Empty;
        var (students, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);
            var entity = await students.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-target"));
            Assert.NotNull(entity);
            original = entity.Timestamp;

            entity.Age = 2;
            await students.UpdateAsync(entity);

            // Scalar projection on an already-enlisted entity: runs after the commit-time stamp
            // rotation, before the save, so it observes the final stamp and the projected Grade
            // lands in the same save.
            transaction.AddSavePreparation(() => {
                observed      = entity.Timestamp;
                entity.Grade  = 9;
            });

            await transaction.CommitAsync();
        }

        Assert.NotEqual(Guid.Empty, observed);
        Assert.NotEqual(original, observed);

        var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
        using (verifyScope) {
            var persisted = await verifier.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-target"));
            Assert.NotNull(persisted);
            Assert.Equal(2, persisted.Age);
            Assert.Equal(9, persisted.Grade);
            Assert.Equal(observed, persisted.Timestamp);
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task SavePreparation_Throws_CommitFails_RestoresStamp_RollsBack() {
        var (seed, seedScope) = _fixture.CreateScopeWithRepository();
        using (seedScope) {
            await seed.AddAsync(new() { FullName = "Prep Fail", Age = 1, Grade = 1, Name = "prep-fail" });
            await seed.CommitAsync();
        }

        var original = Guid.Empty;
        var (students, _, transaction, scope) = _fixture.CreateScopeWithUoW();
        using (scope) {
            students.Join(transaction);
            var entity = await students.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-fail"));
            Assert.NotNull(entity);
            original = entity.Timestamp;

            entity.Age = 3;
            await students.UpdateAsync(entity);
            transaction.AddSavePreparation(() => throw new InvalidOperationException("projection failed"));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await transaction.CommitAsync());

            // The commit-time rotation was rolled back on the tracked entity.
            Assert.Equal(original, entity.Timestamp);
        }

        var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
        using (verifyScope) {
            var persisted = await verifier.FirstOrDefaultAsync(q => q.Where(s => s.Name == "prep-fail"));
            Assert.NotNull(persisted);
            Assert.Equal(1, persisted.Age);
            Assert.Equal(original, persisted.Timestamp);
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

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_FromADifferentSource_Fails_AndKeepsTheRepositoryUsable() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var otherPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():n}.db");
            try {
                var services = new ServiceCollection();
                services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite($"Data Source={otherPath}")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();

                using var otherRoot = services.BuildServiceProvider();
                await using var otherScope = otherRoot.CreateAsyncScope();
                var other = otherScope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();

                var error = Assert.Throws<InvalidOperationException>(() => repo.Join(other));
                Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);

                await repo.AddAsync(new() { FullName = "Survivor", Age = 1, Grade = 1, Name = "survivor" });
                await repo.CommitAsync();
                Assert.Equal(1, await repo.CountAsync(q => q.Where(s => s.Name == "survivor")));
            } finally {
                File.Delete(otherPath);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_WithADifferentBinding_OnTheSameSource_Fails() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>();

            var bound = new ServiceCollection();
            bound.AddSingleton(new RepositoryBinding("other-binding"));
            using var boundRoot = bound.BuildServiceProvider();

            using var transaction = new EfCoreUnitOfWork<TestDbContext>(factory, boundRoot);

            var error = Assert.Throws<InvalidOperationException>(() => repo.Join(transaction));
            Assert.Contains("source", error.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(0, await repo.CountAsync(q => q));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Join_WhenTheUnitOfWorkContextCreationFails_KeepsTheRepositoryUsable() {
        var (repo, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            using var root = new ServiceCollection().BuildServiceProvider();
            using var transaction = new EfCoreUnitOfWork<TestDbContext>(new ThrowingFactory(), root);

            Assert.Throws<InvalidOperationException>(() => repo.Join(transaction));

            await repo.AddAsync(new() { FullName = "After Fail", Age = 2, Grade = 1, Name = "after-fail" });
            await repo.CommitAsync();
            Assert.Equal(1, await repo.CountAsync(q => q.Where(s => s.Name == "after-fail")));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task NonTenancy_Path_Does_Not_Capture_Tenanted_Admissions() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-nontenant-{Guid.NewGuid():n}.db");
        try {
            var services = new ServiceCollection();
            new SchemataRepositoryBuilder(services)
                .UseEntityFrameworkCore<TenantedTestDbContext>((_, opts) => opts.UseSqlite($"Data Source={path};Pooling=False"));
            services.AddRepository<TenantedRow, EfCoreRepository<TenantedTestDbContext, TenantedRow>>();

            await using var root = services.BuildServiceProvider();
            Assert.Null(root.GetService<OriginalStateTrackingMarker>());
            Assert.Null(root.GetService<IOriginalStateReader<TenantedRow>>());

            await using (var initScope = root.CreateAsyncScope()) {
                await using var initDb = await initScope.ServiceProvider
                    .GetRequiredService<IDbContextFactory<TenantedTestDbContext>>().CreateDbContextAsync();
                await initDb.Database.EnsureCreatedAsync();
            }

            await using var scope = root.CreateAsyncScope();
            Assert.Null(scope.ServiceProvider.GetService<OriginalStateTrackingMarker>());
            Assert.Null(scope.ServiceProvider.GetService<IOriginalStateReader<TenantedRow>>());

            await using var repo = scope.ServiceProvider.GetRequiredService<IRepository<TenantedRow>>();
            await using var uow  = repo.Begin();
            var row = new TenantedRow { Name = "non-tenancy-tenanted-row", TenantUid = Guid.NewGuid() };
            await repo.AddAsync(row);
            var reader = new DefaultOriginalStateReader<TenantedRow>();
            Assert.False((await reader.ReadOriginalAsync(repo, row, value => value.TenantUid)).Found);
            await uow.CommitAsync();
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Pooled_DbContext_Reattaches_OriginalTracking_Across_Consecutive_Leases() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-pool-{Guid.NewGuid():n}.db");
        try {
            var services = new ServiceCollection();
            services.AddSingleton<OriginalStateTrackingMarker>();
            services.AddPooledDbContextFactory<TenantedTestDbContext>(
                opts => opts.UseSqlite($"Data Source={path};Pooling=False")
                            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>(),
                poolSize: 1);
            services.AddRepository<TenantedRow, EfCoreRepository<TenantedTestDbContext, TenantedRow>>();
            services.AddScoped<IOriginalStateReader<TenantedRow>, EfCoreOriginalStateReader<TenantedRow>>();

            await using var root = services.BuildServiceProvider();
            await using (var initScope = root.CreateAsyncScope()) {
                await using var initDb = await initScope.ServiceProvider
                    .GetRequiredService<IDbContextFactory<TenantedTestDbContext>>().CreateDbContextAsync();
                await initDb.Database.EnsureCreatedAsync();
            }

            var tenantA = Guid.NewGuid();
            var tenantB = Guid.NewGuid();
            TenantedTestDbContext physicalDb1;
            var row1 = new TenantedRow { Name = "lease-1", TenantUid = tenantA };
            await using (var lease1 = root.CreateAsyncScope()) {
                await using var repo = lease1.ServiceProvider.GetRequiredService<IRepository<TenantedRow>>();
                var reader           = lease1.ServiceProvider.GetRequiredService<IOriginalStateReader<TenantedRow>>();
                await using var uow  = repo.Begin();
                await repo.AddAsync(row1);
                physicalDb1 = ((IUnitOfWork<TenantedTestDbContext>)uow).Context;
                var original = await reader.ReadOriginalAsync(repo, row1, x => x.TenantUid);
                Assert.True(original.Found);
                Assert.Equal(tenantA, original.Value);
                await uow.RollbackAsync();
            }

            // Lease #2 reuses the exact pooled DbContext instance whose ChangeTracker events were reset.
            var row2 = new TenantedRow { Name = "lease-2", TenantUid = tenantB };
            await using (var lease2 = root.CreateAsyncScope()) {
                await using var repo = lease2.ServiceProvider.GetRequiredService<IRepository<TenantedRow>>();
                var reader           = lease2.ServiceProvider.GetRequiredService<IOriginalStateReader<TenantedRow>>();
                await using var uow = new EfCoreUnitOfWork<TenantedTestDbContext>(
                    lease2.ServiceProvider.GetRequiredService<IDbContextFactory<TenantedTestDbContext>>(), lease2.ServiceProvider);
                var physicalDb2 = await uow.EnsureContextAsync();
                Assert.Same(physicalDb1, physicalDb2);

                await physicalDb2.AddAsync(row2);
                row2.TenantUid = null;
                repo.Join(uow);
                Assert.False((await reader.ReadOriginalAsync(repo, row1, x => x.TenantUid)).Found);
                var original = await reader.ReadOriginalAsync(repo, row2, x => x.TenantUid);
                Assert.True(original.Found);
                Assert.Equal(tenantB, original.Value);
                await uow.CommitAsync();
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LazyRepository_Rejects_PostDisposal_Access_Without_Creating_Context(bool asyncDispose) {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-disposed-{Guid.NewGuid():n}.db");
        try {
            var options = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            var countingFactory = new CountingFactory(options);
            var services = new ServiceCollection();
            services.AddSingleton<IDbContextFactory<TestDbContext>>(countingFactory);
            services.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();

            await using var root = services.BuildServiceProvider();
            await using var scope = root.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();

            if (asyncDispose) {
                await repo.DisposeAsync();
            } else {
                repo.Dispose();
            }

            Assert.Throws<ObjectDisposedException>(() => _ = ((IRepositorySource)repo).SourceKey);
            Assert.Throws<ObjectDisposedException>(() => repo.Begin());
            using var otherUow = new EfCoreUnitOfWork<TestDbContext>(countingFactory, scope.ServiceProvider);
            Assert.Throws<ObjectDisposedException>(() => repo.Join(otherUow));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.AddAsync(new() { FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.UpdateAsync(new() { FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => repo.RemoveAsync(new() { FullName = "X", Name = "x", Age = 1, Grade = 1 }));
            Assert.Equal(0, countingFactory.Count);
        } finally {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task LazyRepository_Join_With_Equivalent_NonIdentical_Factories_Does_Not_Create_Idle_Context() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-equiv-{Guid.NewGuid():n}.db");
        try {
            var setupOptions = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            await using (var setup = new TestDbContext(setupOptions)) {
                await setup.Database.EnsureCreatedAsync();
            }

            var repoCounter = new CreationCounter();
            var uowCounter  = new CreationCounter();

            var repoServices = new ServiceCollection();
            repoServices.AddSingleton(repoCounter);
            new SchemataRepositoryBuilder(repoServices)
                .UseEntityFrameworkCore<CountedTestDbContext>((_, opts) => opts
                    .UseSqlite($"Data Source={path};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>(), ServiceLifetime.Transient);
            repoServices.AddRepository<Student, EfCoreRepository<CountedTestDbContext, Student>>();

            var uowServices = new ServiceCollection();
            uowServices.AddSingleton(uowCounter);
            new SchemataRepositoryBuilder(uowServices)
                .UseEntityFrameworkCore<CountedTestDbContext>((_, opts) => opts
                    .UseSqlite($"Data Source={path};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>(), ServiceLifetime.Transient);
            uowServices.AddScoped<IUnitOfWork<CountedTestDbContext>, EfCoreUnitOfWork<CountedTestDbContext>>();

            await using var repoRoot  = repoServices.BuildServiceProvider();
            await using var uowRoot   = uowServices.BuildServiceProvider();
            await using var repoScope = repoRoot.CreateAsyncScope();
            await using var uowScope  = uowRoot.CreateAsyncScope();

            await using var repo = repoScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            await using var uow  = uowScope.ServiceProvider.GetRequiredService<IUnitOfWork<CountedTestDbContext>>();

            repo.Join(uow);
            Assert.Equal(0, repoCounter.Count);
            Assert.Equal(1, uowCounter.Count);

            await repo.AddAsync(new() { FullName = "Equivalent Join", Age = 19, Grade = 1, Name = "equiv-join" });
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
        var pathA = Path.Combine(Path.GetTempPath(), $"schemata-ef-dba-{Guid.NewGuid():n}.db");
        var pathB = Path.Combine(Path.GetTempPath(), $"schemata-ef-dbb-{Guid.NewGuid():n}.db");
        try {
            var servicesA = new ServiceCollection();
            new SchemataRepositoryBuilder(servicesA)
                .UseEntityFrameworkCore<TestDbContext>((_, opts) => opts
                    .UseSqlite($"Data Source={pathA};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            servicesA.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();

            var optionsB = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite($"Data Source={pathB};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            var factoryB = new CountingFactory(optionsB);

            await using var rootA  = servicesA.BuildServiceProvider();
            await using var scopeA = rootA.CreateAsyncScope();
            await using var repoA  = scopeA.ServiceProvider.GetRequiredService<IRepository<Student>>();

            // UoW uses factory for DB B while inheriting ambient SP A (which holds DbContextOptions for DB A).
            await using var uowB = new EfCoreUnitOfWork<TestDbContext>(factoryB, scopeA.ServiceProvider);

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
    public async Task Join_Same_Sqlite_File_Across_ConnectionString_And_DbConnection_Factories_Succeeds() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-mixed-{Guid.NewGuid():n}.db");
        try {
            var connectionString = $"Data Source={path};Pooling=False";
            var setupOptions = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite(connectionString)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            await using (var setup = new TestDbContext(setupOptions)) {
                await setup.Database.EnsureCreatedAsync();
            }

            var servicesStr = new ServiceCollection();
            new SchemataRepositoryBuilder(servicesStr)
                .UseEntityFrameworkCore<TestDbContext>((_, opts) => opts
                    .UseSqlite(connectionString)
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            servicesStr.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();

            await using var uowConnection = new SqliteConnection(connectionString);
            var servicesConn = new ServiceCollection();
            new SchemataRepositoryBuilder(servicesConn)
                .UseEntityFrameworkCore<TestDbContext>((_, opts) => opts
                    .UseSqlite(uowConnection)
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            servicesConn.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();

            await using var rootStr  = servicesStr.BuildServiceProvider();
            await using var rootConn = servicesConn.BuildServiceProvider();
            await using var scopeStr  = rootStr.CreateAsyncScope();
            await using var scopeConn = rootConn.CreateAsyncScope();

            await using var repo = scopeStr.ServiceProvider.GetRequiredService<IRepository<Student>>();
            await using var uow  = scopeConn.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();

            repo.Join(uow);
            await repo.AddAsync(new() { FullName = "Mixed Rep", Age = 21, Grade = 2, Name = "mixed-rep" });
            await uow.CommitAsync();

            await using var verify = new TestDbContext(setupOptions);
            Assert.Equal(1, await verify.Students.CountAsync(s => s.Name == "mixed-rep"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task LazyRepository_Join_Does_Not_Create_Idle_Context() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-lazy-{Guid.NewGuid():n}.db");
        try {
            var options = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            await using (var setup = new TestDbContext(options)) {
                await setup.Database.EnsureCreatedAsync();
            }

            var countingFactory = new CountingFactory(options);
            var services = new ServiceCollection();
            services.AddSingleton<IDbContextFactory<TestDbContext>>(countingFactory);
            services.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();
            services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();

            await using var root = services.BuildServiceProvider();
            await using (var scope = root.CreateAsyncScope()) {
                await using var repo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();
                await using var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork<TestDbContext>>();
                Assert.Equal(0, countingFactory.Count);

                repo.Join(uow);
                Assert.Equal(1, countingFactory.Count);

                await repo.AddAsync(new() { FullName = "Lazy Join", Age = 18, Grade = 1, Name = "lazy-join" });
                await uow.CommitAsync();
                Assert.Equal(1, countingFactory.Count);
            }

            // Disposing a never-used lazy repository must create zero contexts.
            await using (var unusedScope = root.CreateAsyncScope()) {
                await using var unused = unusedScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            }
            Assert.Equal(1, countingFactory.Count);
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_And_DisposeAsync_Still_Dispose_Context_When_Transaction_Dispose_Throws(bool asyncDispose) {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-ef-dispose-{Guid.NewGuid():n}.db");
        try {
            var tracker = new DisposalTracker();
            await using var innerSetup = new SqliteConnection($"Data Source={path};Pooling=False");
            var setupOptions = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite(innerSetup)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;
            await using (var init = new TestDbContext(setupOptions)) {
                await init.Database.EnsureCreatedAsync();
            }

            await using var rawConnection = new SqliteConnection($"Data Source={path};Pooling=False");
            var throwingConnection = new ThrowingTransactionDisposeConnection(rawConnection);
            var options = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite(throwingConnection)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options;

            var factory = new SpyFactory(options, tracker);
            using var sp = new ServiceCollection().BuildServiceProvider();
            var uow = new EfCoreUnitOfWork<TestDbContext>(factory, sp, IsolationLevel.ReadCommitted);
            _ = await uow.EnsureContextAsync();

            if (asyncDispose) {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.DisposeAsync());
                Assert.Equal("tx dispose boom", error.Message);
                Assert.Equal(1, tracker.AsyncDisposed);
            } else {
                var error = Assert.Throws<InvalidOperationException>(() => uow.Dispose());
                Assert.Equal("tx dispose boom", error.Message);
                Assert.Equal(1, tracker.SyncDisposed);
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task BeginTransactionAsync_Initializes_And_Rolls_Back_Uncommitted_Writes() {
        var factory = _fixture.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>();
        await using (var uow = new EfCoreUnitOfWork<TestDbContext>(factory, _fixture.ServiceProvider)) {
            await using var tx = await uow.BeginTransactionAsync(IsolationLevel.Serializable);
            Assert.NotNull(tx);
            var same = await uow.BeginTransactionAsync(IsolationLevel.Serializable);
            Assert.Same(tx, same);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted));

            var db = await uow.EnsureContextAsync();
            db.Students.Add(new() { FullName = "Async Tx", Age = 20, Grade = 1, Name = "async-tx" });
            await db.SaveChangesAsync();
            await uow.RollbackAsync();
        }

        var (verifier, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            Assert.Equal(0, await verifier.CountAsync<Student>(q => q.Where(s => s.Name == "async-tx")));
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task BeginTransactionAsync_Records_Effective_Isolation_From_Unspecified() {
        var factory = _fixture.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>();
        await using var uow = new EfCoreUnitOfWork<TestDbContext>(factory, _fixture.ServiceProvider);
        await using var tx  = await uow.BeginTransactionAsync(IsolationLevel.Unspecified);
        var effective       = tx.GetDbTransaction().IsolationLevel;
        Assert.NotEqual(IsolationLevel.Unspecified, effective);

        var same = await uow.BeginTransactionAsync(effective);
        Assert.Same(tx, same);

        var different = effective == IsolationLevel.ReadCommitted ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.BeginTransactionAsync(different));
        await uow.RollbackAsync();
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnitOfWork_Disposes_Context_If_SourceKey_Creation_Fails(bool beginTransaction) {
        var tracker = new DisposalTracker();
        using var inner = new SqliteConnection("Data Source=:memory:");
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(new BrokenConnectionStringConnection(inner))
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
            .Options;
        var factory = new SpyFactory(options, tracker);
        using var sp = new ServiceCollection().BuildServiceProvider();
        await using var uow = new EfCoreUnitOfWork<TestDbContext>(factory, sp);

        if (beginTransaction) {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.BeginTransactionAsync());
            Assert.Equal(1, tracker.AsyncDisposed);
        } else {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await uow.EnsureContextAsync());
            Assert.Equal(1, tracker.AsyncDisposed);
        }
    }

    private sealed class ThrowingFactory : IDbContextFactory<TestDbContext>
    {
        public TestDbContext CreateDbContext() {
            throw new InvalidOperationException("context creation failed");
        }

        public Task<TestDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) {
            throw new InvalidOperationException("context creation failed");
        }
    }

    private sealed class CountingFactory(DbContextOptions<TestDbContext> options) : IDbContextFactory<TestDbContext>
    {
        public int Count { get; private set; }

        public TestDbContext CreateDbContext() {
            Count++;
            return new(options);
        }

        public Task<TestDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) {
            Count++;
            return Task.FromResult(new TestDbContext(options));
        }
    }

    private sealed class DisposalTracker
    {
        public int SyncDisposed { get; set; }
        public int AsyncDisposed { get; set; }
    }

    private sealed class SpyDbContext(DbContextOptions<TestDbContext> options, DisposalTracker tracker) : TestDbContext(options)
    {
        public override void Dispose() {
            tracker.SyncDisposed++;
            base.Dispose();
        }

        public override ValueTask DisposeAsync() {
            tracker.AsyncDisposed++;
            return base.DisposeAsync();
        }
    }

    private sealed class SpyFactory(DbContextOptions<TestDbContext> options, DisposalTracker tracker) : IDbContextFactory<TestDbContext>
    {
        public TestDbContext CreateDbContext() => new SpyDbContext(options, tracker);

        public Task<TestDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<TestDbContext>(new SpyDbContext(options, tracker));
    }

    private sealed class ThrowingTransactionDisposeConnection(DbConnection inner) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value; }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => new ThrowingTransaction(inner.BeginTransaction(isolationLevel), this);

        protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
            => new ThrowingTransaction(await inner.BeginTransactionAsync(isolationLevel, cancellationToken), this);

        protected override DbCommand CreateDbCommand() {
            var cmd = inner.CreateCommand();
            return new DelegatingCommand(cmd, this);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ThrowingTransaction(DbTransaction inner, DbConnection connection) : DbTransaction
    {
        public DbTransaction Inner => inner;
        public override IsolationLevel IsolationLevel => inner.IsolationLevel;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => inner.Commit();
        public override Task CommitAsync(CancellationToken cancellationToken = default) => inner.CommitAsync(cancellationToken);
        public override void Rollback() => inner.Rollback();
        public override Task RollbackAsync(CancellationToken cancellationToken = default) => inner.RollbackAsync(cancellationToken);

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
                throw new InvalidOperationException("tx dispose boom");
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync() {
            await inner.DisposeAsync();
            throw new InvalidOperationException("tx dispose boom");
        }
    }

    private sealed class DelegatingCommand(DbCommand inner, DbConnection connection) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        protected override DbConnection? DbConnection { get => connection; set { } }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value is ThrowingTransaction throwing ? throwing.Inner : value; }
        public override void Cancel() => inner.Cancel();
        public override int ExecuteNonQuery() => inner.ExecuteNonQuery();
        public override object? ExecuteScalar() => inner.ExecuteScalar();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);
        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CallbackFactory(DbContextOptions<TestDbContext> options, Action onCreate) : IDbContextFactory<TestDbContext>
    {
        public TestDbContext CreateDbContext() {
            onCreate();
            return new(options);
        }

        public Task<TestDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) {
            onCreate();
            return Task.FromResult(new TestDbContext(options));
        }
    }

    private sealed class BrokenConnectionStringConnection(DbConnection inner) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => throw new InvalidOperationException("source key failed");
            set => inner.ConnectionString = value;
        }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);
        protected override DbCommand CreateDbCommand() => inner.CreateCommand();
        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("TenantedRows")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class TenantedRow : ITenant, IIdentifier
    {
        public Guid Uid { get; set; }
        public Guid? TenantUid { get; set; }
        public string? Name { get; set; }
    }

    public sealed class TenantedTestDbContext(DbContextOptions<TenantedTestDbContext> options) : DbContext(options)
    {
        public DbSet<TenantedRow> TenantedRows => Set<TenantedRow>();
    }

    public sealed class CreationCounter
    {
        public int Count { get; set; }
    }

    public sealed class CountedTestDbContext : TestDbContext
    {
        public CountedTestDbContext(DbContextOptions<CountedTestDbContext> options, CreationCounter counter)
            : base(new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite(Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension.Extract(options).ConnectionString)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .Options) {
            counter.Count++;
        }
    }
}
