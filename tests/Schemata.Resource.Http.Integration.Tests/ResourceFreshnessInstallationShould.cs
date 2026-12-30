using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceFreshnessInstallationShould
{
    [Fact]
    public async Task Read_Tag_Is_Accepted_By_Writes_And_Method_Then_Stale_Tag_Is_Rejected() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("CustomFreshness", "true");
            builder.ConfigureTestServices(services => services.AddSingleton<IEntityTagProvider, StudentTags>());
        });
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });

        using var createdHttp = await http.PostAsJsonAsync("/v1/students", new { full_name = "first" });
        Assert.Equal(HttpStatusCode.Created, createdHttp.StatusCode);
        var path = $"/v1/{(await createdHttp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString()}";
        var initialHttp = await http.GetFromJsonAsync<JsonElement>(path);
        var initialTag = initialHttp.GetProperty("etag").GetString();
        Assert.Equal("\"first\"", initialTag);
        using var updated = await http.PatchAsJsonAsync(path, new { full_name = "second", update_mask = "full_name", etag = initialTag });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using var stalePatch = await http.PatchAsJsonAsync(path, new { full_name = "wrong", update_mask = "full_name", etag = initialTag });
        Assert.Equal(HttpStatusCode.Conflict, stalePatch.StatusCode);
        using var staleRemoval = await http.DeleteAsync($"{path}?etag={Uri.EscapeDataString(initialTag!)}");
        Assert.Equal(HttpStatusCode.Conflict, staleRemoval.StatusCode);
        using var stalePreview = await http.GetAsync($"{path}:preview?EntityTag={Uri.EscapeDataString(initialTag!)}");
        Assert.Equal(HttpStatusCode.Conflict, stalePreview.StatusCode);
        var currentHttp = await http.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("second", currentHttp.GetProperty("full_name").GetString());
        var tag = currentHttp.GetProperty("etag").GetString();
        Assert.Equal("\"second\"", tag);
        using var currentPreview = await http.GetAsync($"{path}:preview?EntityTag={Uri.EscapeDataString(tag!)}");
        Assert.Equal(HttpStatusCode.OK, currentPreview.StatusCode);
        using var deleted = await http.DeleteAsync($"{path}?etag={Uri.EscapeDataString(tag!)}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var absent = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
    }

    private sealed class StudentTags : IEntityTagProvider
    {
        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName =>
            detail is Student student ? $"\"{student.FullName}\"" : null;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WithoutFreshness_PublicHttpHost_AllowsStaleTagsAndEmitsNoEntityTag(bool exclusionsFirst, bool repeatInstall) {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("ResourceExclusionsFirst", exclusionsFirst ? "true" : "false");
            builder.UseSetting("ResourceRepeatInstall", repeatInstall ? "true" : "false");
        });
        using var client = host.CreateClient();
        using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = "FreshnessReplay" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(createBody.TryGetProperty("etag", out var createTag) && createTag.ValueKind != JsonValueKind.Null);
        var name = createBody.GetProperty("name").GetString();
        Assert.NotNull(name);

        using var update = new HttpRequestMessage(HttpMethod.Patch, $"/v1/{name}") {
            Content = new StringContent("""{"full_name":"FreshnessUpdated","update_mask":"full_name"}""", Encoding.UTF8, "application/json"),
        };
        update.Headers.TryAddWithoutValidation("If-Match", "W/\"stale\"");
        using var updated = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var updateBody = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("FreshnessUpdated", updateBody.GetProperty("full_name").GetString());
        Assert.False(updateBody.TryGetProperty("etag", out var updateTag) && updateTag.ValueKind != JsonValueKind.Null);
        using var preview = await client.GetAsync($"/v1/{name}:preview?EntityTag={Uri.EscapeDataString("W/\"stale\"")}");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewBody = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("FreshnessUpdated", previewBody.GetProperty("full_name").GetString());
        Assert.False(previewBody.TryGetProperty("etag", out var previewTag) && previewTag.ValueKind != JsonValueKind.Null);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/v1/{name}");
        delete.Headers.TryAddWithoutValidation("If-Match", "W/\"stale\"");
        using var deleted = await client.SendAsync(delete);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await client.GetAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
