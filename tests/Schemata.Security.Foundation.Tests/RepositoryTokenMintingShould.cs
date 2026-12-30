using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Security.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class RepositoryTokenMintingShould
{
    [Fact]
    public async Task GetOrCreate_With_No_Candidate_Inserts_And_Commits_An_Unnamed_Slot() {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Mock<TimeProvider>();
        clock.Setup(p => p.GetUtcNow()).Returns(now);
        var transaction = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<SchemataToken>>();
        repository.Setup(r => r.Begin(IsolationLevel.Serializable)).Returns(transaction.Object);
        SchemataToken? inserted = null;
        repository.Setup(r => r.AddAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .Callback((SchemataToken token, CancellationToken _, MutationOptions _) => {
                      Assert.Null(token.Name);
                      inserted = token;
                  })
                  .ReturnsAsync(MutationResult.Applied);
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IRepository<SchemataToken>))).Returns(repository.Object);
        var store = new RepositoryTokenStore<SchemataToken>(services.Object, clock.Object);

        var row = await store.GetOrCreateAsync("users/u-1", "dpop", "nonce-1", null, TimeSpan.FromMinutes(5));

        Assert.Matches("^[0-9A-F]{64}$", row.Value);
        Assert.Equal(now.UtcDateTime.AddMinutes(5), row.ExpireTime);
        Assert.Equal("users/u-1", row.Parent);
        Assert.Equal("dpop", row.Provider);
        Assert.Equal("nonce-1", row.Key);
        Assert.Null(row.Name);
        Assert.Same(inserted, row);
        repository.Verify(r => r.AddAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        transaction.Verify(t => t.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
