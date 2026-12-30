using System;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class FinalParentShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Create_Does_Not_Build_An_Entitlement_Query_But_Still_Checks_The_Parent() {
        using var factory = new WebAppFactory();
        using var host = factory.WithWebHostBuilder(builder => {
            builder.UseSetting("ParentActions", "forward");
            builder.ConfigureTestServices(services => services.Replace(
                ServiceDescriptor.Singleton<IEntitlementProvider<ParentedRecord, ParentedRecordRequest>, UnexpectedEntitlement>()));
        });
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Auth", "valid");
        http.DefaultRequestHeaders.Add("X-Test-Subject", "create-parent");

        using var denied = await http.PostAsJsonAsync("/v1/parents/denied/records", new { note = "denied" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var allowed = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { note = "admitted" });
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var row = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal("admitted", row.Note);
        Assert.Equal("allowed", row.ParentId);
    }

    private sealed class UnexpectedEntitlement : IEntitlementProvider<ParentedRecord, ParentedRecordRequest>
    {
        public Task<Expression<Func<ParentedRecord, bool>>?> GenerateEntitlementExpressionAsync(
            AccessContext<ParentedRecordRequest> context, ClaimsPrincipal? principal, CancellationToken ct = default) =>
            throw new InvalidOperationException($"Unexpected query for {context.Operation}.");
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Create_With_Separate_Dto_Authorizes_The_Route_Parent_In_Both_Modes() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        using var blockedPreview = await http.PostAsJsonAsync("/v1/parents/denied/records",
            new { parent = "parents/allowed", validate_only = true });
        Assert.Equal(HttpStatusCode.Forbidden, blockedPreview.StatusCode);
        using var preview = await http.PostAsJsonAsync("/v1/parents/allowed/records",
            new { parent = "parents/denied", note = "preview", validate_only = true });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Null(preview.Headers.Location);
        var candidate = await preview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.StartsWith("parents/allowed/records/", candidate.GetProperty("name").GetString());
        Assert.Equal("preview", candidate.GetProperty("note").GetString());
        using var denied = await http.PostAsJsonAsync("/v1/parents/denied/records", new { parent = "parents/allowed" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var allowed = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { parent = "parents/denied" });
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);

        await using var database = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var persisted = Assert.Single(await database.ParentedRecords.ToListAsync());
        Assert.Equal("allowed", persisted.ParentId);
        Assert.StartsWith("parents/allowed/records/", persisted.CanonicalName);
    }
}
