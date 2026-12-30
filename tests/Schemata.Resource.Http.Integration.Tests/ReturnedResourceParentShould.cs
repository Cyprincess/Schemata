#nullable enable

using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReturnedResourceParentShould
{
    [Fact]
    public async Task Method_Returning_Another_Resource_Uses_Its_Parent_And_Replays_Without_Another_Write() {
        using var factory = new WebAppFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("ForeignMethod", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var createdStudent = await http.PostAsJsonAsync("/v1/students", new { full_name = "source", age = 20 });
        Assert.Equal(HttpStatusCode.Created, createdStudent.StatusCode);
        var source = (await createdStudent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        using var createdRecord = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { note = "destination" });
        Assert.Equal(HttpStatusCode.Created, createdRecord.StatusCode);
        var target = (await createdRecord.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();

        for (var attempt = 0; attempt < 2; attempt++) {
            using var response = await http.PostAsJsonAsync($"/v1/{source}:returnRecord", new { request_id = "return-record" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var detail = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(target, detail.GetProperty("name").GetString());
            Assert.Equal("parents/allowed", detail.GetProperty("parent").GetString());
        }

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.Equal(21, await db.Students.Where(row => row.CanonicalName == source).Select(row => row.Age).SingleAsync());
    }
}

