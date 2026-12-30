using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton.Entities;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Report.Testing;

internal static class ReportTenantContinuationScenario
{
    internal const string SubjectHeader = "x-test-subject";
    internal const string TenantHeader = "x-test-tenant";
    internal const string FirstTenant = "11111111-1111-1111-1111-111111111111";
    internal const string SecondTenant = "22222222-2222-2222-2222-222222222222";

    internal static SnapshotRelationFixture Create() => new(services => {
        var first = new SchemataTenant { Uid = Guid.Parse(FirstTenant), Timestamp = Guid.Parse(FirstTenant), Name = FirstTenant };
        var second = new SchemataTenant { Uid = Guid.Parse(SecondTenant), Timestamp = Guid.Parse(SecondTenant), Name = SecondTenant };
        var tenants = new Mock<ITenantManager<SchemataTenant>>(MockBehavior.Strict);
        tenants.Setup(manager => manager.FindByTenantId(first.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(first);
        tenants.Setup(manager => manager.FindByTenantId(second.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(second);
        tenants.Setup(manager => manager.FindByHost(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((SchemataTenant?)null);

        services.AddHttpContextAccessor();
        services.AddRepository<SchemataTenant, EfCoreRepository<TestDbContext, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TestDbContext, SchemataTenantHost>>();
        services.AddSingleton(tenants.Object);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantResolver, TestTenantResolver>());
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        var builder = new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        builder.UseState(state => state.CookiePrefix = "r.");
        builder.ForTenant((_, tenant, root) => {
            tenant.AddReportExecution<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
                root.GetRequiredService<ReportRegistration>());
            foreach (var resource in root.GetRequiredService<ResourceRegistry>().Resources) {
                tenant.AddResourceExecution(resource);
            }
        });
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(new TenancyPipeline()));
    });

    private sealed class TenancyPipeline : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => {
            app.Use(async (context, continuation) => {
                context.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier,
                    context.Request.Headers[SubjectHeader].ToString())], "test"));
                await continuation();
            });
            app.UseMiddleware<SchemataTenancyMiddleware<SchemataTenant>>();
            app.UseMiddleware<SchemataTenantPrincipalMiddleware<SchemataTenant>>();
            next(app);
        };
    }

    private sealed class TestTenantResolver(IHttpContextAccessor accessor) : ITenantResolver
    {
        public Task<Guid?> ResolveAsync(CancellationToken ct = default) => Task.FromResult<Guid?>(
            Guid.TryParse(accessor.HttpContext?.Request.Headers[TenantHeader].ToString(), out var uid) ? uid : null);
    }
}
