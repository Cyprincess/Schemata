using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Moq;
using Schemata.Caching.Skeleton;
using Xunit;

namespace Schemata.Tenancy.Caching.Tests;

public sealed class SessionCacheShould
{
    [Fact]
    public async Task Set_Uses_Session_Namespace_And_Propagates_InFlight_Cancellation() {
        var backend = new Mock<ICacheProvider>(MockBehavior.Strict);
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(value => value.GetService(typeof(ISynchronousCacheBackend))).Returns((object?)null);
        using var cancellation = new CancellationTokenSource();
        var payload = new byte[] { 1 };
        backend.Setup(value => value.SetAsync("session\u001ecancelled", payload, It.IsAny<CacheEntryOptions>(), cancellation.Token))
            .Returns((string _, byte[] _, CacheEntryOptions _, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        var sessions = new SessionCache(backend.Object, services.Object);

        var write = sessions.SetAsync("cancelled", payload, new DistributedCacheEntryOptions(), cancellation.Token);
        Assert.False(write.IsCompleted);
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }
}
