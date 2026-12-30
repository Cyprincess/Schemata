using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Tenancy.Foundation.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

public sealed class TenantRepositoryRegistrationShould
{
    private static readonly Guid TenantUid = new("af389646-d9c8-4528-b9b5-5167e78769a7");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Tenant_Database_For_The_Host_Catalog(bool derived) {
        var services = new ServiceCollection();
        new SchemataTenancyBuilder<SchemataTenant>(services).UseRepositories(builder => {
            if (derived) {
                builder.UseDatabase<SchemataTenant, CustomCatalogHost, EfCoreRepository<Catalog, CustomCatalogHost>>(source =>
                    source.AddRepositorySource<Catalog>((_, options) => options.UseSqlite("Data Source=:memory:")));
            } else {
                builder.UseDatabase<SchemataTenant, SchemataTenantHost, EfCoreRepository<Catalog, SchemataTenantHost>>(source =>
                    source.AddRepositorySource<Catalog>((_, options) => options.UseSqlite("Data Source=:memory:")));
            }
        });
        await using var root = BuildHost(services);
        var options = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        await using var cache = new MemoryCacheTenantProviderCache(options);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, options);

        var error = await Assert.ThrowsAsync<ArgumentException>(async () => await factory.CreateServiceProviderAsync(TenantUid));
        Assert.Equal("TEntity", error.ParamName);
    }

    [Fact]
    public async Task Reject_Repository_Composition_Without_A_Verified_Tenant() {
        var configured = false;
        var services = new ServiceCollection();
        new SchemataTenancyBuilder<SchemataTenant>(services).UseRepositories(_ => configured = true);
        await using var root = BuildHost(services, Guid.Empty);
        var options = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        await using var cache = new MemoryCacheTenantProviderCache(options);
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, options);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.CreateServiceProviderAsync(TenantUid));
        Assert.Contains("verified tenant identifier", error.Message, StringComparison.Ordinal);
        Assert.False(configured);
    }

    private static ServiceProvider BuildHost(IServiceCollection services, Guid? reportedUid = null) {
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(TenantUid, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new SchemataTenant { Uid = reportedUid ?? TenantUid, Timestamp = Guid.NewGuid() });
        return services.AddSingleton(manager.Object).BuildServiceProvider();
    }

    private sealed class CustomCatalogHost : SchemataTenantHost;

    private sealed class Catalog(DbContextOptions<Catalog> options) : DbContext(options);
}
