using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantProviderFailureShould
{
    [Fact]
    public async Task Bootstrap_Disposal_Failure_Does_Not_Acquire_A_Provider_Lease() {
        var tenant = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var failure = new InvalidOperationException("bootstrap cleanup");
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        manager.As<IAsyncDisposable>().Setup(value => value.DisposeAsync()).Throws(failure);
        await using var root = new ServiceCollection().AddScoped(_ => manager.Object).BuildServiceProvider();
        var cache = new Mock<ITenantProviderCache>(MockBehavior.Strict);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache.Object, Options.Create(new SchemataTenancyOptions()));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateServiceProviderAsync(tenant.Uid).AsTask()));
        cache.Verify(value => value.LeaseVersionAsync(
            It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Func<IServiceProvider>>(), It.IsAny<CancellationToken>(),
            It.IsAny<Func<bool>?>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalidated_Builder_And_Waiter_Resolve_The_Current_Catalog(bool replace) {
        var id = Guid.NewGuid();
        SchemataTenant? current = new() { Uid = id, Timestamp = Guid.NewGuid() };
        var fresh = new SchemataTenant { Uid = id, Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(id, It.IsAny<CancellationToken>()))
               .Returns(() => ValueTask.FromResult<SchemataTenant?>(Volatile.Read(ref current)));
        await using var root = new ServiceCollection().AddSingleton(manager.Object).BuildServiceProvider();
        var options = new SchemataTenancyOptions();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var builds = 0;
        options.DynamicOverrides.Add((_, _, _) => {
            if (Interlocked.Increment(ref builds) == 1) {
                started.SetResult();
                Assert.True(unblock.Wait(TimeSpan.FromSeconds(10)));
            }
        });
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(options));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        var builder = Task.Run(() => factory.CreateServiceProviderAsync(id).AsTask());
        Task<ITenantProviderLease> waiter;
        IServiceProvider? winner = null;
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            waiter = factory.CreateServiceProviderAsync(id).AsTask();
            Assert.False(waiter.IsCompleted);
            Volatile.Write(ref current, replace ? fresh : null);
            await cache.RemoveAsync(id.ToString());
            if (replace) {
                await using var lease = await factory.CreateServiceProviderAsync(id);
                Assert.Same(fresh, lease.Provider.GetRequiredService<SchemataTenant>());
                winner = lease.Provider;
            }
        } finally {
            unblock.Set();
        }

        if (replace) {
            await using var rebuilt = await builder.WaitAsync(TimeSpan.FromSeconds(10));
            await using var waited = await waiter.WaitAsync(TimeSpan.FromSeconds(10));
            await using var subsequent = await factory.CreateServiceProviderAsync(id);
            Assert.Same(winner, rebuilt.Provider);
            Assert.Same(winner, waited.Provider);
            Assert.Same(winner, subsequent.Provider);
            Assert.Equal(2, builds);
        } else {
            await Assert.ThrowsAsync<Schemata.Tenancy.Skeleton.Tenancy.TenantResolveException>(() => builder.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAsync<Schemata.Tenancy.Skeleton.Tenancy.TenantResolveException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, builds);
        }
    }

    [Fact]
    public async Task Snapshot_Invalidated_During_Catalog_Read_Cannot_Build_A_Provider() {
        var old = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var updated = new SchemataTenant { Uid = old.Uid, Timestamp = Guid.NewGuid() };
        var options = Options.Create(new SchemataTenancyOptions());
        var catalog = new TenantSnapshotStore<SchemataTenant>(options);
        var releaseOld = new TaskCompletionSource<SchemataTenant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.SetupSequence(value => value.FindByTenantId(old.Uid, It.IsAny<CancellationToken>()))
               .Returns(new ValueTask<SchemataTenant?>(releaseOld.Task))
               .Returns(new ValueTask<SchemataTenant?>(updated))
               .Returns(new ValueTask<SchemataTenant?>(updated));
        await using var root = new ServiceCollection().AddSingleton(manager.Object).AddSingleton(catalog).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(options);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, options);
        var builds = 0;
        options.Value.DynamicOverrides.Add((_, _, _) => Interlocked.Increment(ref builds));
        var pending = factory.CreateServiceProviderAsync(old.Uid).AsTask();
        Assert.False(pending.IsCompleted);

        try {
            new TenantSnapshotCache<SchemataTenant>(catalog).Invalidate(old);
            await cache.RemoveAsync(old.Uid.ToString());
            await using var winner = await factory.CreateServiceProviderAsync(old.Uid);
            releaseOld.TrySetResult(old);
            await using var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Same(updated, result.Provider.GetRequiredService<SchemataTenant>());
            Assert.Same(winner.Provider, result.Provider);
            Assert.Equal(1, builds);
        } finally {
            releaseOld.TrySetResult(old);
        }
    }

    [Fact]
    public async Task Override_Source_Failure_Allows_A_Fresh_Provider_And_Lease_Cleanup() {
        var tenant = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var failure = new InvalidOperationException("override source");
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        await using var root = new ServiceCollection().AddSingleton(manager.Object).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions()));
        var singleton = new Mock<IDisposable>();
        var options = new SchemataTenancyOptions();
        options.DynamicOverrides.Add((_, _, _) => throw failure);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateServiceProviderAsync(tenant.Uid).AsTask()));

        options.DynamicOverrides.Clear();
        options.DynamicOverrides.Add((_, services, _) => services.AddSingleton<IDisposable>(_ => singleton.Object));
        await using var lease = await factory.CreateServiceProviderAsync(tenant.Uid);
        Assert.Same(tenant, lease.Provider.GetRequiredService<SchemataTenant>());
        Assert.Same(singleton.Object, lease.Provider.GetRequiredService<IDisposable>());
        await cache.RemoveAsync(tenant.Uid.ToString());
        singleton.Verify(value => value.Dispose(), Times.Never);
        await lease.DisposeAsync();
        await lease.DisposeAsync();
        singleton.Verify(value => value.Dispose(), Times.Once);
    }
}
