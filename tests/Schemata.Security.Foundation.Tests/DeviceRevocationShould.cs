using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Tests;

public class DeviceRevocationShould
{
    [Fact]
    public async Task Revoke_Only_Live_Tokens_Bound_To_The_Selected_Device_And_Commit_Once() {
        var matching = new SchemataToken { Name = "matching", DeviceId = "device-1", Status = Statuses.Valid };
        var other    = new SchemataToken { Name = "other", DeviceId = "device-2", Status = Statuses.Valid };
        var revoked  = new SchemataToken { Name = "revoked", DeviceId = "device-1", Status = Statuses.Revoked };
        var rows     = new[] { matching, other, revoked }.AsQueryable();
        var repository = new Mock<IRepository<SchemataToken>>();
        repository.Setup(r => r.ListAsync(
                       It.IsAny<Func<IQueryable<SchemataToken>, IQueryable<SchemataToken>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataToken>, IQueryable<SchemataToken>> query, CancellationToken _, QueryOptions _) =>
                      Enumerate(query(rows)));
        repository.Setup(r => r.UpdateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync(MutationResult.Applied);
        var services = new Mock<IServiceProvider>();
        services.Setup(provider => provider.GetService(typeof(IRepository<SchemataToken>))).Returns(repository.Object);
        var store = new RepositoryTokenStore<SchemataToken>(services.Object, Mock.Of<TimeProvider>());

        var count = await store.RevokeByDeviceAsync("device-1");

        Assert.Equal(1, count);
        Assert.Equal(Statuses.Revoked, matching.Status);
        Assert.Equal(Statuses.Valid, other.Status);
        Assert.Equal(Statuses.Revoked, revoked.Status);
        repository.Verify(r => r.UpdateAsync(matching, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(r => r.UpdateAsync(other, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.UpdateAsync(revoked, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async IAsyncEnumerable<SchemataToken> Enumerate(IEnumerable<SchemataToken> rows) {
        await Task.CompletedTask;
        foreach (var row in rows) {
            yield return row;
        }
    }
}
