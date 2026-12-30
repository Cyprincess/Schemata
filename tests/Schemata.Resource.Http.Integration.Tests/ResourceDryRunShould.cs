using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
[Trait("Category", "Integration")]
public class ResourceDryRunShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    [Fact]
    public async Task Create_ValidateOnly_Returns_Preview_And_Persists_Nothing() {
        var fullName = $"HttpDryRun{Guid.NewGuid():N}";
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/v1/students",
            new StringContent($$"""{"full_name":"{{fullName}}","validate_only":true}""",
                Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var detail = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(fullName, detail.GetProperty("full_name").GetString());
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<TestDbContext>>()
                                          .CreateDbContextAsync();
        Assert.False(await db.Students.AnyAsync(row => row.FullName == fullName));

        using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = fullName });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var stored = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new Uri($"/v1/{stored.GetProperty("name").GetString()}", UriKind.Relative), created.Headers.Location);
        Assert.Equal(fullName, stored.GetProperty("full_name").GetString());
        Assert.True(await db.Students.AnyAsync(row => row.FullName == fullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Without_A_Detail_Returns_No_Content_For_Live_And_Preview(bool validateOnly) {
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IRepositoryAddAdvisor<Trash>, RejectTrash>()));
        using var client = host.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/trashes", new { full_name = "rejected", validate_only = validateOnly });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.False(await db.Trashes.AnyAsync(row => row.FullName == "rejected"));
    }

    private sealed class RejectTrash : IRepositoryAddAdvisor<Trash>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<Trash> repository, Trash row,
            MutationOptions options, CancellationToken ct = default) =>
            Task.FromResult(row.FullName == "rejected" ? AdviseResult.Handle : AdviseResult.Continue);
    }

    [Fact]
    public async Task Update_ValidateOnly_Uses_Live_Mask_And_Freshness_Without_Saving() {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("CustomFreshness", "true"));
        using var client = host.CreateClient();
        using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = "stored", grade = 3 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var detail = await created.Content.ReadFromJsonAsync<JsonElement>();
        var path = $"/v1/{detail.GetProperty("name").GetString()}";
        var tag = detail.GetProperty("etag").GetString();

        using var stale = await client.PatchAsJsonAsync(path, new { validate_only = true, etag = "\"stale\"" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var invalid = await client.PatchAsJsonAsync(path, new { validate_only = true, update_mask = "invalid_field" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var result = await client.PatchAsJsonAsync(path, new {
            validate_only = true, full_name = "preview", grade = 99, update_mask = "full_name", etag = tag,
        });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var preview = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("preview", preview.GetProperty("full_name").GetString());
        Assert.Equal(3, preview.GetProperty("grade").GetInt32());
        var stored = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("stored", stored.GetProperty("full_name").GetString());
        Assert.Equal(tag, stored.GetProperty("etag").GetString());
    }
}
