using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Caching.Skeleton;
using StackExchange.Redis;
using Xunit;

namespace Schemata.Caching.Redis.Integration.Tests;

[Trait("Layer", "Integration")]
public class RedisCacheRegistrationShould
{
    [Fact]
    public async Task AddRedisCache_Routes_Outlet_Operations_To_Redis_Until_A_Later_Selection() {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.Is<RedisKey[]>(keys => keys[0] == "__data__:{entry}"),
                       It.IsAny<RedisValue[]>(), CommandFlags.None))
          .ReturnsAsync(RedisResult.Create(1));
        var services = new ServiceCollection();
        var multiplexer = new Mock<IConnectionMultiplexer>(MockBehavior.Strict);
        multiplexer.Setup(connection => connection.GetDatabase(-1, null)).Returns(db.Object);
        services.AddSingleton(multiplexer.Object);
        services.AddRedisCache();

        using (var provider = services.BuildServiceProvider()) {
            await provider.GetRequiredService<ICacheProvider>().SetAsync("entry", [1], new());
        }

        var writes = new List<string>();
        var replacement = new Mock<ICacheBackend>();
        replacement.Setup(cache => cache.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                        It.IsAny<CancellationToken>()))
                   .Callback((string key, byte[] _, CacheEntryOptions _, CancellationToken _) => writes.Add(key))
                   .Returns(Task.CompletedTask);
        services.AddCacheBackend(_ => replacement.Object);

        using (var provider = services.BuildServiceProvider()) {
            await provider.GetRequiredService<ICacheProvider>().SetAsync("other", [2], new());
        }
        Assert.Equal("other", Assert.Single(writes));
        Assert.Single(db.Invocations);
    }

}
