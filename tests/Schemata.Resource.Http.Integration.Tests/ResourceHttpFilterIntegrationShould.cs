using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class ResourceHttpFilterIntegrationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ResourceHttpFilterIntegrationShould(WebAppFactory factory) { _factory = factory; }

    private static async Task SeedAsync(HttpClient client) {
        await client.PostAsJsonAsync("/v1/students", new Student { FullName = "Alice", Age = 18 });
        await client.PostAsJsonAsync("/v1/students", new Student { FullName = "Bob", Age   = 25 });
        await client.PostAsJsonAsync("/v1/students", new Student { FullName = "Carol", Age = 9 });
    }

    private static List<JsonElement> GetStudents(JsonElement body) {
        // Resource list responses use the pluralized, lowercase collection name.
        if (body.TryGetProperty("students", out var arr)) {
            var list = new List<JsonElement>();
            foreach (var elem in arr.EnumerateArray()) {
                list.Add(elem);
            }

            return list;
        }

        return [];
    }

    [Theory]
    [InlineData("tags == other_tags", false)]
    [InlineData("tags == ['a']", false)]
    [InlineData("tags == other_tags", true)]
    [InlineData("tags == ['a']", true)]
    public async Task Cel_Collection_Equality_Filters_SQLite_Rows_Locally(string equality, bool paged) {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        (string Name, int Age, string[] Tags)[] rows = paged
            ? [("wrong-case", 19, ["A"]), ("young", 10, ["a"]), ("first", 20, ["a"]), ("second", 21, ["a"])]
            : [("match", 20, ["a"]), ("different", 20, ["b"]), ("young", 10, ["a"])];
        foreach (var (name, age, tags) in rows) {
            using var created = await client.PostAsJsonAsync("/v1/students", new {
                full_name = name, age, tags, other_tags = new[] { "a" },
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        var filter = Uri.EscapeDataString("age > 18 && " + equality);
        if (!paged) {
            using var unpaged = await client.GetAsync("/v1/students?language=cel&filter=" + filter);
            Assert.Equal(HttpStatusCode.OK, unpaged.StatusCode);
            Assert.Equal("match", Assert.Single(GetStudents(await unpaged.Content.ReadFromJsonAsync<JsonElement>()))
                .GetProperty("full_name").GetString());
            return;
        }

        var url = "/v1/students?language=cel&order_by=age&page_size=1&filter=" + filter;
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("first", Assert.Single(GetStudents(body)).GetProperty("full_name").GetString());
        Assert.Equal(2, body.GetProperty("total_size").GetInt32());
        var token = body.GetProperty("next_page_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        using var next = await client.GetAsync(url + "&page_token=" + Uri.EscapeDataString(token!));
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var last = await next.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("second", Assert.Single(GetStudents(last)).GetProperty("full_name").GetString());
        Assert.Equal(2, last.GetProperty("total_size").GetInt32());
        Assert.False(last.TryGetProperty("next_page_token", out var continuation) && continuation.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task Filter_ByAge_ReturnsOnlyMatchingStudents() {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        foreach (var (name, age) in new[] { ("Alice", 18), ("Bob", 25), ("Carol", 9) }) {
            using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = name, age });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using var response = await client.GetAsync("/v1/students?filter=age%20%3C%2020");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body     = await response.Content.ReadFromJsonAsync<JsonElement>();
        var students = GetStudents(body);

        var ages = students.Select(student => {
            Assert.True(student.TryGetProperty("age", out var age));
            return age.GetInt32();
        });
        Assert.Equal([9, 18], ages.Order());
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Aip_Residual_Substring_Combines_With_The_Native_Age_Filter() {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        string? expected = null;
        foreach (var (name, age) in new[] { ("Alice", 20), ("Alicia", 10), ("alice", 20), ("Bob", 20) }) {
            using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = name, age });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            if (name == "Alice") {
                expected = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
            }
        }

        using var response = await client.GetAsync("/v1/students?order_by=age%20desc,full_name&filter="
            + Uri.EscapeDataString("age >= 18 AND full_name:\"Ali\""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var student = Assert.Single(GetStudents(await response.Content.ReadFromJsonAsync<JsonElement>()));
        Assert.Equal(expected, student.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Filter_IncompatibleLiteral_ReturnsInvalidFilter() {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(
            "/v1/students?filter=" + Uri.EscapeDataString("age = 'hello'"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var violation = Assert.Single(body.GetProperty("error").GetProperty("details").EnumerateArray()
                                            .Where(d => d.TryGetProperty("field_violations", out _))
                                            .SelectMany(d => d.GetProperty("field_violations").EnumerateArray()));
        Assert.Equal("filter", violation.GetProperty("field").GetString());
        Assert.Equal(ResourceResources.INVALID_FILTER, violation.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PageSize_LimitsResults() {
        var client = _factory.CreateClient();
        await SeedAsync(client);

        var response = await client.GetAsync("/v1/students?page_size=2");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body     = await response.Content.ReadFromJsonAsync<JsonElement>();
        var students = GetStudents(body);

        Assert.Equal(2, students.Count);

        var hasToken = body.TryGetProperty("next_page_token", out var tokenProp)
                    || body.TryGetProperty("nextPageToken", out tokenProp);
        Assert.True(hasToken, "Response should contain a next_page_token");
        Assert.False(string.IsNullOrWhiteSpace(tokenProp.GetString()), "next_page_token should be non-empty");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_BindsSnakeCaseOrderingAndDeletedVisibility(bool showDeleted) {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        var fullName = $"BindingVisibility{showDeleted}";
        foreach (var age in new[] { 10, 30, 20 }) {
            var created = await client.PostAsync("/v1/trashes",
                new StringContent(JsonSerializer.Serialize(new { full_name = fullName, age }), Encoding.UTF8,
                                  "application/json"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var entity = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(fullName, entity.GetProperty("full_name").GetString());
            if (age == 30) {
                var deleted = await client.DeleteAsync("/v1/" + entity.GetProperty("name").GetString());
                Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            }
        }

        var query = "/v1/trashes?filter=" + Uri.EscapeDataString($"full_name=\"{fullName}\"")
                  + "&order_by=age%20desc&show_deleted=" + showDeleted.ToString().ToLowerInvariant();
        var response = await client.GetAsync(query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(showDeleted ? new[] { 30, 20, 10 } : new[] { 20, 10 },
                     body.GetProperty("trashes").EnumerateArray().Select(entity => entity.GetProperty("age").GetInt32()));
    }

}
