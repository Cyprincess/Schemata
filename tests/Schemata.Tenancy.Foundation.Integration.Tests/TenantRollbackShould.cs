using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Integration.Tests.Fixtures;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantRollbackShould
{
    [Fact]
    public async Task Host_Insert_Failure_Rolls_Back_Removal_And_Tenant_Version() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantCatalogDatabase>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantCatalogDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantCatalogDatabase, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        await using var root = services.BuildServiceProvider();
        var tenant = new SchemataTenant { Name = "rollback" };
        await using (var scope = root.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TenantCatalogDatabase>();
            await db.Database.EnsureCreatedAsync();
            var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await manager.CreateAsync(tenant, default);
            await manager.SetHostsAsync(tenant, ["old.test"], default);
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_host BEFORE INSERT ON SchemataTenantHosts WHEN NEW.Host = 'rejected.test' BEGIN SELECT RAISE(ABORT, 'rejected host'); END;");
        }
        var version = tenant.Timestamp;
        await using (var scope = root.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                manager.SetHostsAsync(tenant, ["first-new.test", "rejected.test"], default).AsTask());
            var rejected = Assert.IsType<SqliteException>(failure.InnerException);
            Assert.Contains("rejected host", rejected.Message, StringComparison.Ordinal);
        }
        await using var verification = root.CreateAsyncScope();
        var dbAfter = verification.ServiceProvider.GetRequiredService<TenantCatalogDatabase>();
        var stored = await dbAfter.Set<SchemataTenant>().SingleAsync();
        var host = await dbAfter.Set<SchemataTenantHost>().SingleAsync();
        Assert.Equal(version, stored.Timestamp);
        Assert.Equal(version, tenant.Timestamp);
        Assert.Equal("old.test", host.Host);
        Assert.Equal(tenant.CanonicalName, host.Parent);

        var lookup = verification.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
        Assert.Equal(tenant.Uid, (await lookup.FindByHost("old.test", default))?.Uid);
        Assert.Null(await lookup.FindByHost("first-new.test", default));
        Assert.Null(await lookup.FindByHost("rejected.test", default));
    }
}
