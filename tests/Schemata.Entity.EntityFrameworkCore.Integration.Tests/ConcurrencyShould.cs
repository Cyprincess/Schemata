using System;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.EntityFrameworkCore.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests;

[Trait("Category", "Integration")]
public class ConcurrencyShould : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Fact]
    public async Task FreshUpdate_BumpsTimestamp() {
        var id = await SeedAsync("fresh");

        Guid original;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                original        = entity.Timestamp;
                entity.FullName = "updated";
                await repository.UpdateAsync(entity);
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                Assert.Equal("updated", entity.FullName);
                Assert.NotEqual(original, entity.Timestamp);
                Assert.NotEqual(Guid.Empty, entity.Timestamp);
            }
        }
    }

    [Fact]
    public async Task ConcurrentUpdateSameToken_OneAborts_NoLostUpdate() {
        var id = await SeedAsync("concurrent");

        var (repoA, scopeA) = _fixture.CreateScopeWithRepository();
        var (repoB, scopeB) = _fixture.CreateScopeWithRepository();
        var rolledBack = false;

        using (scopeA)
        using (scopeB) {
            await using var loser = repoB.Begin();
            loser.AddRollbackSink(() => rolledBack = true);
            var entityA = await LoadAsync(repoA, id);
            var entityB = await LoadAsync(repoB, id);

            Assert.NotNull(entityA);
            Assert.NotNull(entityB);
            entityA.FullName = "winner";
            entityB.FullName = "loser";

            // Both stage their write while the row still carries the original token.
            await repoA.UpdateAsync(entityA);
            await repoB.UpdateAsync(entityB);

            await repoA.CommitAsync();

            await Assert.ThrowsAsync<AbortedException>(() => loser.CommitAsync());
        }

        Assert.True(rolledBack);
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                Assert.Equal("winner", entity.FullName);
            }
        }
    }

    [Fact]
    public async Task Stale_Snapshot_Cannot_Write_A_Different_Field_After_The_Winner_Commits() {
        var id = await SeedAsync("disjoint-stale");

        var (first, firstScope) = _fixture.CreateScopeWithRepository();
        var (second, secondScope) = _fixture.CreateScopeWithRepository();
        using (firstScope)
        using (secondScope) {
            var winner = Assert.IsType<Student>(await LoadAsync(first, id));
            var loser = Assert.IsType<Student>(await LoadAsync(second, id));

            winner.FullName = "winner";
            await first.UpdateAsync(winner);
            await first.CommitAsync();

            loser.Score = 42;
            await second.UpdateAsync(loser);
            await Assert.ThrowsAsync<AbortedException>(() => second.CommitAsync());
        }

        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var persisted = Assert.IsType<Student>(await LoadAsync(repository, id));
            Assert.Equal("winner", persisted.FullName);
            Assert.Null(persisted.Score);
        }
    }

    [Fact]
    public async Task StaleToken_Aborts() {
        var id = await SeedAsync("stale");

        Guid stale;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                stale = entity.Timestamp;
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                entity.FullName = "advanced";
                await repository.UpdateAsync(entity);
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                entity.Timestamp = stale;
                entity.FullName  = "rejected";
                await repository.UpdateAsync(entity);
                await Assert.ThrowsAsync<AbortedException>(() => repository.CommitAsync());
            }
        }
    }

    [Fact]
    public async Task RepeatedUpdate_BeforeCommit_CommitsOnce() {
        var id = await SeedAsync("repeat");

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                entity.FullName = "first";
                await repository.UpdateAsync(entity);
                entity.FullName = "second";
                await repository.UpdateAsync(entity);
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                Assert.Equal("second", entity.FullName);
            }
        }
    }

    [Fact]
    public async Task RepeatedUpdate_AcrossCommits_CommitsBoth() {
        var id = await SeedAsync("repeat-commit");

        Student? carried;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                carried = await LoadAsync(repository, id);
                Assert.NotNull(carried);
                carried.FullName = "first";
                await repository.UpdateAsync(carried);
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                carried.FullName = "second";
                await repository.UpdateAsync(carried);
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                Assert.Equal("second", entity.FullName);
            }
        }
    }

    [Fact]
    public async Task CommittedToken_MatchesReloadedRow() {
        var id = await SeedAsync("token");

        Guid inMemory;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                entity.FullName = "updated";
                await repository.UpdateAsync(entity);
                await repository.CommitAsync();
                inMemory = entity.Timestamp;
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                Assert.NotEqual(Guid.Empty, inMemory);
                Assert.Equal(inMemory, entity.Timestamp);
            }
        }
    }

    [Fact]
    public async Task StaleDelete_Aborts() {
        var id = await SeedAsync("stale-delete");

        Guid stale;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                stale = entity.Timestamp;
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var entity = await LoadAsync(repository, id);
                Assert.NotNull(entity);
                entity.FullName = "advanced";
                await repository.UpdateAsync(entity);
                await repository.CommitAsync();
            }
        }

        Student? carried;
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                carried = await LoadAsync(repository, id);
                Assert.NotNull(carried);
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                carried.Timestamp = stale;
                await repository.RemoveAsync(carried);
                await Assert.ThrowsAsync<AbortedException>(() => repository.CommitAsync());
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                Assert.NotNull(await LoadAsync(repository, id));
            }
        }
    }

    private async Task<Guid> SeedAsync(string name) {
        var id = Guid.NewGuid();
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repository.AddAsync(new() {
                                          Uid      = id,
                                          FullName = name,
                                          Name     = name,
                                          Age      = 20,
                                          Grade    = 1,
                                      });
            await repository.CommitAsync();
        }

        return id;
    }

    private static ValueTask<Student?> LoadAsync(IRepository<Student> repository, Guid id) {
        return repository.FirstOrDefaultAsync<Student>(q => q.Where(s => s.Uid == id));
    }
}
