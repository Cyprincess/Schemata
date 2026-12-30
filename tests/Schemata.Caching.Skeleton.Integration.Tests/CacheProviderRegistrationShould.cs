using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Caching.Memory;
using Xunit;

namespace Schemata.Caching.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public class CacheProviderRegistrationShould
{
    [Fact]
    public async Task Last_Explicit_Selection_Serves_Operations_In_Either_Order() {
        await AssertSelectedServes(secondRegisteredLast: true);
        await AssertSelectedServes(secondRegisteredLast: false);
    }

    private static async Task AssertSelectedServes(bool secondRegisteredLast) {
        using var first  = new MemoryCacheBackend();
        using var second = new MemoryCacheBackend();
        var selected = secondRegisteredLast ? second : first;
        var other    = secondRegisteredLast ? first : second;

        using var provider = Build(services => {
            if (secondRegisteredLast) {
                services.AddCacheBackend(_ => first);
                services.AddCacheBackend(_ => second);
            } else {
                services.AddCacheBackend(_ => second);
                services.AddCacheBackend(_ => first);
            }
        });

        var outlet = provider.GetRequiredService<ICacheProvider>();
        await outlet.SetAsync("key", [1], new());
        Assert.False(await outlet.TryAddAsync("key", [2], new()));
        Assert.Equal(new byte[] { 1 }, await selected.GetAsync("key"));
        Assert.Null(await other.GetAsync("key"));
    }

    private static ServiceProvider Build(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider();
    }
}
