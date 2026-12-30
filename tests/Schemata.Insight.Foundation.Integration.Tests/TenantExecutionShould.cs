using System;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Insight.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantExecutionShould
{
    [Fact]
    public async Task A_Tenant_Can_Continue_Its_Query_But_Another_Tenant_Cannot_Replay_It() {
        var tenants = new ConcurrentDictionary<Guid, SchemataTenant>();
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid identifier, CancellationToken _) => new ValueTask<SchemataTenant?>(
                tenants.GetOrAdd(identifier, static value => new SchemataTenant { Uid = value, Timestamp = Guid.NewGuid(), Name = value.ToString() })));
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(manager.Object)
            .AddSchemataInsight();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        PagedSourceFixture.Register(services, 3, 8, 13);
        var builder = new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        builder.UseState(state => state.CookiePrefix = "n.");
        builder.ForTenant((_, tenant, _) => tenant.AddInsightExecution());
        using var root = services.BuildServiceProvider();

        var tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        await using var cache = new MemoryCacheTenantProviderCache(tenancy);
        var scopes = new SchemataTenantServiceScopeFactory<SchemataTenant>(
            root, new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, tenancy));
        var tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test"));
        await using var issuer = await scopes.CreateAsync(new(tenant));
        await using var same = await scopes.CreateAsync(new(tenant));
        await using var other = await scopes.CreateAsync(new(otherTenant));

        var first = await issuer.ServiceProvider.GetRequiredService<IInsightService>().QueryAsync(Request(), caller);
        Assert.Equal(3, Assert.Single(first.Rows)["value"]);
        Assert.NotNull(first.NextPageToken);

        var second = await same.ServiceProvider.GetRequiredService<IInsightService>().QueryAsync(Request(first.NextPageToken), caller);
        Assert.Equal(8, Assert.Single(second.Rows)["value"]);

        var sibling = other.ServiceProvider.GetRequiredService<IInsightService>();
        var rejected = await Assert.ThrowsAsync<InsightValidationException>(() =>
            sibling.QueryAsync(Request(first.NextPageToken), caller).AsTask());
        Assert.Equal("INVALID_ARGUMENT", rejected.Status);
        Assert.Equal(3, Assert.Single((await sibling.QueryAsync(Request(), caller)).Rows)["value"]);
    }

    private static QueryInsightRequest Request(string? token = null) =>
        new() { Sources = [new() { Alias = "p", Name = "values" }], PageSize = 1, PageToken = token };
}
