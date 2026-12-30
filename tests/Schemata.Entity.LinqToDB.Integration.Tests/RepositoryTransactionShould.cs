using System;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Category", "Integration")]
public class RepositoryTransactionShould : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Fact]
    public async Task CommitAsync_CommitsTransaction() {
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                await repository.AddAsync(new() {
                                              Uid      = Guid.NewGuid(),
                                              FullName = "Tx-Alice",
                                              Age      = 18,
                                              Grade    = 1,
                                              Name     = "tx-alice",
                                          });
                await repository.CommitAsync();
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var found = await repository.FirstOrDefaultAsync(q => q.Where(s => s.Name == "tx-alice"));
                Assert.NotNull(found);
                Assert.Equal("Tx-Alice", found.FullName);
            }
        }
    }

    [Fact]
    public async Task Dispose_WithoutCommit_RollsBack() {
        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                await repository.AddAsync(new() {
                                              Uid      = Guid.NewGuid(),
                                              FullName = "Tx-Rollback",
                                              Age      = 25,
                                              Grade    = 5,
                                              Name     = "tx-rollback",
                                          });
                // Scope disposal rolls back the pending transaction.
            }
        }

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                var found = await repository.FirstOrDefaultAsync(q => q.Where(s => s.Name == "tx-rollback"));
                Assert.Null(found);
            }
        }
    }

    [Fact]
    public async Task Empty_Commit_Leaves_The_Repository_Usable_For_Its_First_Write() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repository.CommitAsync();
            Assert.Equal(0, await repository.CountAsync(q => q));
            await repository.AddAsync(new() { Name = "after-empty-commit", FullName = "First write" });
            await repository.CommitAsync();
        }

        var (reader, readScope) = _fixture.CreateScopeWithRepository();
        using (readScope) {
            var stored = await reader.FirstOrDefaultAsync(q => q.Where(row => row.Name == "after-empty-commit"));
            Assert.Equal("First write", stored?.FullName);
        }
    }
}
