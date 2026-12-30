using System;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Entity.Repository.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Entities;
using Xunit;

namespace Schemata.Entity.Repository.Integration.Tests;

[Trait("Category", "Integration")]
public class UidStampingShould : IAsyncLifetime
{
    private readonly RepositoryFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task Add_SchemataProcess_AssignsNonEmptyUid() {
        var entity = new SchemataProcess {
            DefinitionName    = "test",
            DefinitionVersion = "1",
            Name              = "process-1",
        };

        var (repository, scope) = _fixture.CreateScope<SchemataProcess>();
        using (scope) {
            await repository.AddAsync(entity);
            await repository.CommitAsync();
        }

        Assert.NotEqual(Guid.Empty, entity.Uid);
        var (reader, readScope) = _fixture.CreateScope<SchemataProcess>();
        using (readScope) {
            var persisted = await reader.FirstOrDefaultAsync(q => q.Where(row => row.Name == "process-1"));
            Assert.Equal(entity.Uid, persisted?.Uid);
        }
    }

}