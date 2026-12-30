using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Foundation.State;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantDataProtectionProviderShould
{
    private static readonly Guid TenantA = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = new("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Scoped_Protectors_Reject_Continuations_From_Another_Tenant_Or_The_Host() {
        var backend = new EphemeralDataProtectionProvider();
        var tenant = new SchemataTenant { Uid = TenantA, Timestamp = Guid.NewGuid() };
        var other = new SchemataTenant { Uid = TenantB, Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(TenantA, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        manager.Setup(value => value.FindByTenantId(TenantB, It.IsAny<CancellationToken>())).ReturnsAsync(other);
        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.AddSingleton<IDataProtectionProvider>(backend);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseState(state =>
            state.CookiePrefix = state.TenantUid == TenantA ? "tenant-a" : "tenant-b");
        await using var root = services.BuildServiceProvider();
        var tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        await using var cache = new MemoryCacheTenantProviderCache(tenancy);
        var providers = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, tenancy);
        var scopes = new SchemataTenantServiceScopeFactory<SchemataTenant>(root, providers);

        await using var a = await scopes.CreateAsync(new(TenantA));
        await using var b = await scopes.CreateAsync(new(TenantB));
        var protectA = a.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("continuation");
        var protectB = b.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("continuation");
        var hostProvider = root.GetRequiredService<IDataProtectionProvider>();
        var host = hostProvider.CreateProtector("continuation");
        var profile = a.ServiceProvider.GetRequiredService<TenantStateProfile>();
        var cursorA = protectA.Protect("cursor-a");
        var cursorB = protectB.Protect("cursor-b");

        Assert.Equal(TenantA, profile.TenantUid);
        Assert.Equal("tenant-a", profile.CookiePrefix);
        Assert.Same(backend, hostProvider);
        Assert.Equal("cursor-a", protectA.Unprotect(cursorA));
        Assert.Equal("cursor-b", protectB.Unprotect(cursorB));
        Assert.Throws<CryptographicException>(() => protectB.Unprotect(cursorA));
        Assert.Throws<CryptographicException>(() => protectA.Unprotect(cursorB));
        Assert.Throws<CryptographicException>(() => host.Unprotect(cursorA));
        Assert.Throws<CryptographicException>(() => hostProvider.CreateProtector("Schemata.Tenancy").Unprotect(cursorA));
        Assert.Equal("host-cursor", backend.CreateProtector("continuation").Unprotect(host.Protect("host-cursor")));
    }

    [Fact]
    public async Task State_Opt_In_Without_Host_Provider_Fails_At_Tenant_Container_Build() {
        var tenant = new SchemataTenant { Uid = TenantA, Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(TenantA, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseState(state => state.CookiePrefix = "tenant-a");
        await using var root = services.BuildServiceProvider();
        var tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        var providers = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, new MemoryCacheTenantProviderCache(tenancy), tenancy);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await providers.CreateServiceProviderAsync(TenantA));
    }

    [Fact]
    public async Task State_Opt_In_Without_Cookie_Prefix_Fails_At_Tenant_Container_Build() {
        var tenant = new SchemataTenant { Uid = TenantA, Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(TenantA, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        new SchemataTenancyBuilder<SchemataTenant>(services).UseState(_ => { });
        await using var root = services.BuildServiceProvider();
        var tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        var providers = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, new MemoryCacheTenantProviderCache(tenancy), tenancy);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await providers.CreateServiceProviderAsync(TenantA));
    }
}
