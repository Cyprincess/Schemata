#nullable enable

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.ResourceTransport;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class AddressedUpdateShould
{
    [Fact]
    public async Task Create_On_Missing_Commits_Only_The_Addressed_Leaf_And_Parent() {
        const string target = "parents/allowed/records/requested";
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.AddSingleton<IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>, UseAddressedName>();
            services.AddSingleton<IRepositoryAddAdvisor<ParentedRecord>, AddressedAdmission>();
        }));
        using var http = host.CreateClient();
        var path = $"/v1/{target}";
        foreach (var input in new[] { "other-leaf", "other-parent", null }) {
            using var denied = await http.PatchAsJsonAsync(path, new { allow_missing = true, note = input });
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        }
        using var skipped = await http.PatchAsJsonAsync(path, new { allow_missing = true, note = "skip" });
        Assert.Equal(HttpStatusCode.NoContent, skipped.StatusCode);
        using var created = await http.PatchAsJsonAsync(path, new {
            allow_missing = true, update_mask = "ignored_on_missing", parent = "parents/untrusted", note = "created",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var detail = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(target, detail.GetProperty("name").GetString());
        Assert.Equal("allowed", detail.GetProperty("parent_id").GetString());
        var read = await http.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("created", read.GetProperty("note").GetString());
        using var existing = await http.PatchAsJsonAsync(path, new { allow_missing = true, update_mask = "note", note = "updated" });
        Assert.Equal(HttpStatusCode.OK, existing.StatusCode);

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var persisted = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal(target, persisted.CanonicalName);
        Assert.Equal("requested", persisted.Name);
        Assert.Equal("allowed", persisted.ParentId);
        Assert.Equal("updated", persisted.Note);
    }

}
