using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceFreshnessShould
{
    [Theory]
    [InlineData("")]
    [InlineData("uid,update_time")]
    public async Task Patch_Empty_Effective_Mask_Returns_Current_Detail_Without_Writing(string mask) {
        using var baseline = new WebAppFactory();
        var time = new ControllableTime(new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var changes = new StudentCommitObserver();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("CustomFreshness", "true");
            builder.ConfigureTestServices(services => {
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton<IRepositoryCommittedAdvisor<Student>>(changes);
            });
        });
        using var http = host.CreateClient();
        using var created = await http.PostAsJsonAsync("/v1/students", new { full_name = "before", age = 7 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var name = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        var url = $"/v1/{name}";
        var initial = await http.GetFromJsonAsync<JsonElement>(url);
        var tag = initial.GetProperty("etag").GetString();
        Assert.NotNull(tag);
        Assert.Equal(1, changes.Count);
        time.Advance(TimeSpan.FromDays(1));

        using var patch = new HttpRequestMessage(HttpMethod.Patch, url) {
            Content = JsonContent.Create(new { full_name = "ignored", age = 42, update_mask = mask }),
        };
        patch.Headers.TryAddWithoutValidation("If-Match", tag);
        using var unchanged = await http.SendAsync(patch);
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        var detail = await unchanged.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((name, "before", 7, tag, initial.GetProperty("timestamp").GetGuid(), initial.GetProperty("update_time").GetDateTime()),
            (detail.GetProperty("name").GetString(), detail.GetProperty("full_name").GetString(), detail.GetProperty("age").GetInt32(),
                detail.GetProperty("etag").GetString(), detail.GetProperty("timestamp").GetGuid(), detail.GetProperty("update_time").GetDateTime()));
        Assert.Equal(1, changes.Count);

        using var write = await http.PatchAsJsonAsync(url, new { full_name = "written", etag = tag });
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
        var current = await write.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("written", current.GetProperty("full_name").GetString());
        Assert.NotEqual(tag, current.GetProperty("etag").GetString());
        Assert.Equal(2, changes.Count);

        using var stale = await http.PatchAsJsonAsync(url, new { full_name = "stale", update_mask = mask, etag = tag });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var failure = (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("ABORTED", failure.GetProperty("status").GetString());
        var info = Assert.Single(failure.GetProperty("details").EnumerateArray(),
            value => value.GetProperty("@type").GetString() == "type.googleapis.com/google.rpc.ErrorInfo");
        Assert.Equal("CONCURRENCY_MISMATCH", info.GetProperty("reason").GetString());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var persisted = await db.Students.AsNoTracking().SingleAsync(row => row.CanonicalName == name);
        Assert.Equal(("written", time.GetUtcNow().UtcDateTime, current.GetProperty("timestamp").GetGuid()),
            (persisted.FullName, persisted.UpdateTime, persisted.Timestamp));
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public async Task Patch_Empty_Mask_Without_Freshness_Still_Does_Not_Write() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        using var created = await http.PostAsJsonAsync("/v1/students", new { full_name = "before" });
        var original = await created.Content.ReadFromJsonAsync<JsonElement>();
        var url = $"/v1/{original.GetProperty("name").GetString()}";
        using var result = await http.PatchAsJsonAsync(url, new { full_name = "ignored", update_mask = "", etag = "stale" });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var response = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("before", response.GetProperty("full_name").GetString());
        Assert.Equal(original.GetProperty("timestamp").GetGuid(), response.GetProperty("timestamp").GetGuid());
        Assert.False(response.TryGetProperty("etag", out var tag) && tag.ValueKind != JsonValueKind.Null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("uid")]
    public async Task Patch_Allows_Missing_With_An_Empty_Effective_Mask(string mask) {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        const string name = "students/created-by-empty-mask";
        var url = $"/v1/{name}";
        using var missing = await http.PatchAsJsonAsync(url, new { full_name = "created", update_mask = mask });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var created = await http.PatchAsJsonAsync(url, new {
            full_name = "created", age = 7, update_mask = mask, allow_missing = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var result = await created.Content.ReadFromJsonAsync<JsonElement>();
        var persisted = await http.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal((name, "created", 7, result.GetProperty("timestamp").GetGuid()),
            (persisted.GetProperty("name").GetString(), persisted.GetProperty("full_name").GetString(),
                persisted.GetProperty("age").GetInt32(), persisted.GetProperty("timestamp").GetGuid()));
    }

    private sealed class StudentCommitObserver : IRepositoryCommittedAdvisor<Student>
    {
        public int Order => 0;
        public int Count { get; private set; }
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<Student> repository,
            MutationOptions options, CancellationToken ct = default) {
            Count++;
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
