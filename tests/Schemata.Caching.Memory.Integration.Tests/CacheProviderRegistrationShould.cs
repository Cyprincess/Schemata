using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Caching.Memory;
using Schemata.Caching.Skeleton;
using Xunit;

namespace Schemata.Caching.Memory.Integration.Tests;

[Trait("Layer", "Integration")]
public class CacheProviderRegistrationShould
{
    [Fact]
    public async Task AddMemoryCacheProvider_After_A_Factory_Selection_Serves_The_Typed_Backend() {
        using var factory = new MemoryCacheBackend();
        await factory.SetAsync("factory-only", [9], new());

        using var provider = Build(services => {
            services.AddCacheBackend(_ => factory);
            services.AddMemoryCacheProvider();
        });
        var outlet = provider.GetRequiredService<ICacheProvider>();

        Assert.Null(await outlet.GetAsync("factory-only"));

        await outlet.SetAsync("typed", [1], new());
        Assert.Equal(new byte[] { 1 }, await provider.GetRequiredService<MemoryCacheBackend>().GetAsync("typed"));
        Assert.Null(await factory.GetAsync("typed"));
    }

    [Fact]
    public async Task Repeated_Same_Selection_Shares_State_Through_One_Outlet() {
        using var provider = Build(services => {
            services.AddMemoryCacheProvider();
            services.AddMemoryCacheProvider();
        });

        var scalar     = provider.GetRequiredService<ICacheProvider>();
        var enumerable = Assert.Single(provider.GetServices<ICacheProvider>());

        await scalar.SetAsync("key", [1], new());
        Assert.Equal(new byte[] { 1 }, await enumerable.GetAsync("key"));

        await enumerable.CollectionAddAsync("set", "one", new());
        Assert.Equal("one", Assert.Single((await scalar.CollectionMembersAsync("set"))!));
    }

    [Fact]
    public async Task Conditional_And_Collection_Operations_Share_The_Selected_Backend_State() {
        using var provider = Build(services => services.AddMemoryCacheProvider());
        var scalar     = provider.GetRequiredService<ICacheProvider>();
        var enumerable = Assert.Single(provider.GetServices<ICacheProvider>());

        Assert.True(await scalar.TryAddAsync("key", [1], new()));
        Assert.Equal(new byte[] { 1 }, await scalar.GetAsync("key"));
        Assert.True(await scalar.TryReplaceAsync("key", [1], [2], new()));
        Assert.Equal(new byte[] { 2 }, await enumerable.GetAsync("key"));

        await enumerable.CollectionAddAsync("set", "one", new());
        await enumerable.CollectionAddAsync("set", "two", new());
        await scalar.CollectionRemoveAsync("set", "one");
        Assert.Equal("two", Assert.Single((await scalar.CollectionMembersAsync("set"))!));
        await enumerable.CollectionClearAsync("set");
        Assert.Null(await scalar.CollectionMembersAsync("set"));
    }

    private static ServiceProvider Build(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider();
    }
}
