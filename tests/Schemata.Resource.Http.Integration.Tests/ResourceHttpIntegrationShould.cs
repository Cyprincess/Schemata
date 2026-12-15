using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Core.Building;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class ResourceHttpIntegrationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ResourceHttpIntegrationShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Get_AllStudents_Returns200WithList() {
        var client = _factory.CreateClient();
        var created = await client.PostAsync("/v1/students",
                                             new StringContent("""{"full_name":"HttpListStudent"}""", Encoding.UTF8,
                                                               "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var response = await client.GetAsync("/v1/students");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // AIP-132/AIP-140: repeated results ride the plural collection field.
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, body.GetProperty("students").ValueKind);
        var listed = Assert.Single(body.GetProperty("students").EnumerateArray(),
                                   s => s.GetProperty("full_name").GetString() == "HttpListStudent");
        Assert.False(string.IsNullOrWhiteSpace(listed.GetProperty("name").GetString()));
        Assert.Equal(JsonValueKind.Number, body.GetProperty("total_size").ValueKind);
        Assert.True(body.GetProperty("total_size").GetInt32() >= 1);
        Assert.True(!body.TryGetProperty("next_page_token", out var token) || token.ValueKind == JsonValueKind.Null);
    }

    [Theory]
    [InlineData(TotalSizeMode.Estimated)]
    [InlineData(TotalSizeMode.None)]
    [InlineData(TotalSizeMode.Exact)]
    public async Task Get_PagedStudents_PreservesTotalPresenceAndContinuation(TotalSizeMode mode) {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<SchemataResourceOptions>(options => options.TotalSize = mode)));
        using var client = factory.CreateClient();
        var fullName = $"CountPresence{mode}";
        for (var i = 0; i < 2; i++) {
            var created = await client.PostAsync("/v1/students",
                new StringContent(JsonSerializer.Serialize(new { full_name = fullName }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var student = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(fullName, student.GetProperty("full_name").GetString());
        }

        var query = "/v1/students?filter=" + Uri.EscapeDataString($"full_name=\"{fullName}\"") + "&page_size=1";
        var response = await client.GetAsync(query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var first = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(fullName, Assert.Single(first.GetProperty("students").EnumerateArray())
                                          .GetProperty("full_name").GetString());
        if (mode == TotalSizeMode.Exact) {
            Assert.Equal(2, first.GetProperty("total_size").GetInt32());
        } else {
            Assert.False(first.TryGetProperty("total_size", out _));
        }

        var token = first.GetProperty("next_page_token").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        var next = await client.GetAsync(query + "&page_token=" + Uri.EscapeDataString(token));
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var second = await next.Content.ReadFromJsonAsync<JsonElement>();
        var firstName = Assert.Single(first.GetProperty("students").EnumerateArray()).GetProperty("name").GetString();
        var secondName = Assert.Single(second.GetProperty("students").EnumerateArray()).GetProperty("name").GetString();
        Assert.NotEqual(firstName, secondName);
        Assert.False(second.TryGetProperty("next_page_token", out _));
    }

    [Fact]
    public async Task Post_NewStudent_Returns201() {
        var client   = _factory.CreateClient();
        var response = await client.PostAsync("/v1/students",
                                              new StringContent("""{"full_name":"Test"}""", Encoding.UTF8,
                                                                "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Test", body.GetProperty("full_name").GetString());
        var name = body.GetProperty("name").GetString();
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.StartsWith("students/", name);
        var uid = body.GetProperty("uid").GetString();
        Assert.NotNull(uid);
        Assert.NotEqual(Guid.Empty, Guid.Parse(uid));
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("*", true, true)]
    [InlineData("", false, false)]
    [InlineData("uid", false, false)]
    [InlineData("full_name", true, false)]
    [InlineData("uid,full_name", true, false)]
    public async Task Patch_UpdateMaskControlsPersistedBusinessFields(
        string? mask,
        bool    updatesName,
        bool    replacesPopulatedFields
    ) {
        var client = _factory.CreateClient();
        var original = $"Mask-{Guid.NewGuid():n}";
        var created = await client.PostAsync("/v1/students",
            new StringContent(JsonSerializer.Serialize(new { full_name = original, age = 7, grade = 3 }),
                              Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        var name = createdBody.GetProperty("name").GetString();
        var uid = createdBody.GetProperty("uid").GetString();
        var payload = mask is null
            ? JsonSerializer.Serialize(new { full_name = "Changed", age = 42, grade = 9 })
            : JsonSerializer.Serialize(new { full_name = "Changed", age = 42, grade = 9, update_mask = mask });

        var updated = await client.PatchAsync($"/v1/{name}",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var fetched = await client.GetFromJsonAsync<JsonElement>($"/v1/{name}");
        Assert.Equal(updatesName ? "Changed" : original, fetched.GetProperty("full_name").GetString());
        Assert.Equal(replacesPopulatedFields ? 42 : 7, fetched.GetProperty("age").GetInt32());
        Assert.Equal(replacesPopulatedFields ? 9 : 3, fetched.GetProperty("grade").GetInt32());
        Assert.Equal(uid, fetched.GetProperty("uid").GetString());
        Assert.Equal(name, fetched.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Patch_WildcardMask_ClearsNullableAndDefaultBusinessFields_WhileRetainingSystemFields() {
        var client   = _factory.CreateClient();
        var original = $"Wildcard-{Guid.NewGuid():n}";
        var created = await client.PostAsync("/v1/students",
            new StringContent(JsonSerializer.Serialize(new { full_name = original, age = 12, grade = 5 }),
                              Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        var name = createdBody.GetProperty("name").GetString();
        var uid  = createdBody.GetProperty("uid").GetString();

        var updated = await client.PatchAsync($"/v1/{name}",
            new StringContent(JsonSerializer.Serialize(new { age = 0, grade = 0, update_mask = "*" }),
                              Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var fetched = await client.GetFromJsonAsync<JsonElement>($"/v1/{name}");
        Assert.True(!fetched.TryGetProperty("full_name", out var fn) || fn.ValueKind == JsonValueKind.Null);
        Assert.Equal(0, fetched.GetProperty("age").GetInt32());
        Assert.Equal(0, fetched.GetProperty("grade").GetInt32());
        Assert.Equal(uid, fetched.GetProperty("uid").GetString());
        Assert.Equal(name, fetched.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/v1/{name}")).StatusCode);
    }

    [Fact]
    public async Task Delete_ExistingStudent_Returns204() {
        var client  = _factory.CreateClient();
        var created = await client.PostAsJsonAsync("/v1/students", new Student { FullName = "ToDelete" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var body    = await created.Content.ReadFromJsonAsync<JsonElement>();
        var gotName = body.TryGetProperty("name", out var nameProp) || body.TryGetProperty("Name", out nameProp);
        Assert.True(gotName);

        var name     = nameProp.GetString();
        Assert.NotNull(name);
        var response = await client.DeleteAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Delete_MissingStudent_WithoutAllowMissing_Returns404() {
        var client   = _factory.CreateClient();
        var response = await client.DeleteAsync("/v1/students/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_MissingStudent_WithAllowMissing_Returns204() {
        var client   = _factory.CreateClient();
        var response = await client.DeleteAsync("/v1/students/does-not-exist?allow_missing=true");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task GetCustomMethod_Preview_Returns200WithBody() {
        var client = _factory.CreateClient();
        var created = await client.PostAsync("/v1/students",
                                             new StringContent("""{"full_name":"Previewable"}""", Encoding.UTF8,
                                                               "application/json"));
        var body = await created.Content.ReadFromJsonAsync<Student>();

        Assert.NotNull(body);
        var response = await client.GetAsync($"/v1/{body.Name}:preview");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Previewable", preview.GetProperty("full_name").GetString());
    }

    [Fact]
    public async Task GetCustomMethod_PostVerb_IsRejected() {
        var client  = _factory.CreateClient();
        var created = await client.PostAsJsonAsync("/v1/students", new Student { FullName = "PostRejected" });
        var body    = await created.Content.ReadFromJsonAsync<Student>();

        Assert.NotNull(body);
        var response = await client.PostAsJsonAsync($"/v1/{body.Name}:preview", new Student());

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task SoftDeleteUndeleteAndExpunge_Lifecycle_ReturnsExpectedStates() {
        var client = _factory.CreateClient();

        var created = await client.PostAsync("/v1/trashes",
                                             new StringContent("""{"full_name":"Disposable"}""", Encoding.UTF8,
                                                               "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        var name       = createBody.GetProperty("name").GetString();
        Assert.NotNull(name);

        var deleted = await client.DeleteAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var deleteBody = await deleted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.String, deleteBody.GetProperty("delete_time").ValueKind);

        var undeleted = await client.PostAsync($"/v1/{name}:undelete",
                                               new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, undeleted.StatusCode);
        var undeleteBody = await undeleted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(!undeleteBody.TryGetProperty("delete_time", out var restoredDeleteTime)
                 || restoredDeleteTime.ValueKind == JsonValueKind.Null);

        var deletedAgain = await client.DeleteAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.OK, deletedAgain.StatusCode);

        var expunged = await client.PostAsync($"/v1/{name}:expunge",
                                              new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, expunged.StatusCode);

        var fetched = await client.GetAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.NotFound, fetched.StatusCode);

        // A GET miss alone cannot distinguish expunge from a hidden tombstone: query with the
        // soft-delete filter suppressed and require the row to be physically gone.
        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Trash>>();
        {
            var row = await repository.FirstOrDefaultAsync(query => query.Where(candidate => candidate.CanonicalName == name), default, new QueryOptions(IgnoreSoftDelete: true));
            Assert.Null(row);
        }
    }
}
