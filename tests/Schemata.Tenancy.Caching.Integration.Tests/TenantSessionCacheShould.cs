using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Caching.Memory;
using Schemata.Caching.Skeleton;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Caching.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantSessionCacheShould
{
    private static readonly Guid TenantA = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = new("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task SessionCache_Frames_Session_Keys_Away_From_Business_Keys_Per_Tenant() {
        var backend = new MemoryCacheBackend();
        using var providerA = ComposeSessionProvider(TenantA, backend);
        using var providerB = ComposeSessionProvider(TenantB, backend);

        var sessionsA = providerA.GetRequiredService<IDistributedCache>();
        var sessionsB = providerB.GetRequiredService<IDistributedCache>();
        var businessA = providerA.GetRequiredService<ICacheProvider>();

        await sessionsA.SetAsync("shared", new byte[] { 1 }, new DistributedCacheEntryOptions());
        await sessionsB.SetAsync("shared", new byte[] { 2 }, new DistributedCacheEntryOptions());

        Assert.Equal(new byte[] { 1 }, await sessionsA.GetAsync("shared"));
        Assert.Equal(new byte[] { 2 }, await sessionsB.GetAsync("shared"));

        await businessA.SetAsync("shared", new byte[] { 8 }, new CacheEntryOptions());
        await businessA.SetAsync("business-shared", new byte[] { 9 }, new CacheEntryOptions());

        Assert.Equal(new byte[] { 1 }, await sessionsA.GetAsync("shared"));
        Assert.Equal(new byte[] { 2 }, await sessionsB.GetAsync("shared"));
        Assert.Equal(new byte[] { 8 }, await businessA.GetAsync("shared"));
        Assert.Equal(new byte[] { 9 }, await businessA.GetAsync("business-shared"));
    }

    [Fact]
    public async Task SessionCache_Options_Map_Verbatim_And_Refresh_Preserves_The_Absolute_Ceiling() {
        var clock = new FakeTimeProvider();
        using var provider = ComposeSessionProvider(TenantA, new MemoryCacheBackend(clock));
        var sessions = provider.GetRequiredService<IDistributedCache>();

        await sessions.SetAsync("bounded", new byte[] { 7 }, new DistributedCacheEntryOptions {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2),
            SlidingExpiration               = TimeSpan.FromMinutes(1),
        });

        clock.Advance(TimeSpan.FromSeconds(30));
        await sessions.RefreshAsync("bounded");

        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(new byte[] { 7 }, await sessions.GetAsync("bounded"));

        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.Null(await sessions.GetAsync("bounded"));
    }

    [Fact]
    public async Task Cancel_A_Pending_Session_Write_At_The_Tenant_Backend() {
        using var cancellation = new CancellationTokenSource();
        var backend = new Mock<ICacheBackend>(MockBehavior.Strict);
        backend.Setup(value => value.SetAsync(
                It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), cancellation.Token))
            .Returns((string _, byte[] _, CacheEntryOptions _, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        using var provider = ComposeSessionProvider(TenantA, backend.Object);
        var sessions = provider.GetRequiredService<IDistributedCache>();

        var write = sessions.SetAsync("cancelled", new byte[] { 1 }, new DistributedCacheEntryOptions(), cancellation.Token);
        Assert.False(write.IsCompleted);
        backend.Verify(value => value.SetAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), cancellation.Token), Times.Once);
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Synchronous_Members_Reject_An_Asynchronous_Backend_Without_Blocking_The_Request_Thread() {
        var pending = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Mock<ICacheBackend>();
        backend.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        using var provider = ComposeSessionProvider(TenantA, backend.Object);
        var sessions = provider.GetRequiredService<IDistributedCache>();

        var read = sessions.GetAsync("slow");
        Assert.False(read.IsCompleted);

        try {
            await Assert.ThrowsAsync<NotSupportedException>(
                () => Task.Run(() => sessions.Get("slow")).WaitAsync(TimeSpan.FromSeconds(30)));
        } finally {
            pending.TrySetResult(new byte[] { 3 });
        }
        Assert.Equal(new byte[] { 3 }, await read);
    }

    [Fact]
    public async Task Synchronous_Members_Keep_The_Tenant_Namespace_And_Agree_With_Asynchronous_Members() {
        var backend = new MemoryCacheBackend();
        using var providerA = ComposeSessionProvider(TenantA, backend);
        using var providerB = ComposeSessionProvider(TenantB, backend);
        var sessionsA = providerA.GetRequiredService<IDistributedCache>();
        var sessionsB = providerB.GetRequiredService<IDistributedCache>();
        var businessA = providerA.GetRequiredService<ICacheProvider>();

        sessionsA.Set("shared", new byte[] { 1 }, new DistributedCacheEntryOptions());
        sessionsB.Set("shared", new byte[] { 2 }, new DistributedCacheEntryOptions());
        await businessA.SetAsync("shared", new byte[] { 9 }, new CacheEntryOptions());

        Assert.Equal(new byte[] { 1 }, sessionsA.Get("shared"));
        Assert.Equal(new byte[] { 2 }, sessionsB.Get("shared"));
        Assert.Equal(new byte[] { 1 }, await sessionsA.GetAsync("shared"));
        Assert.Equal(new byte[] { 9 }, await businessA.GetAsync("shared"));
    }

    [Fact]
    public async Task Composite_Resolution_Keeps_The_Tenant_Synchronous_Binding_Ahead_Of_A_Host_Capability() {
        var backend = new Mock<ICacheBackend>();
        var host = new Mock<ISynchronousCacheBackend>(MockBehavior.Strict);
        var tenant = new SchemataTenant { Uid = TenantA, Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(TenantA, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        var settings = new SchemataTenancyOptions { ProviderMaxCapacity = 10 };
        settings.DynamicOverrides.Add((_, services, _) => {
            var cache = new TenantCacheBuilder<SchemataTenant>(services, TenantA);
            cache.UseShared(backend.Object);
            cache.UseSessionCache();
        });
        var options = Options.Create(settings);

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.AddSingleton(host.Object);
        using var root = services.BuildServiceProvider();
        await using var providers = new MemoryCacheTenantProviderCache(options);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, providers, options);

        await using var lease = await factory.CreateServiceProviderAsync(TenantA);
        var sessions = lease.Provider.GetRequiredService<IDistributedCache>();

        await Assert.ThrowsAsync<NotSupportedException>(
            () => Task.Run(() => sessions.Get("shared")).WaitAsync(TimeSpan.FromSeconds(30)));
        host.VerifyNoOtherCalls();
    }

    private static ServiceProvider ComposeSessionProvider(Guid tenant, ICacheBackend backend) {
        var services = new ServiceCollection();
        var builder  = new TenantCacheBuilder<SchemataTenant>(services, tenant);
        builder.UseShared(backend);
        builder.UseSessionCache();
        return services.BuildServiceProvider();
    }
}
