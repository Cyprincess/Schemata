using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Linking;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Resource.Foundation.Linking;
using Schemata.Resource.Foundation.Models;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class LinkHeaderShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public LinkHeaderShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public void Resource_Adapter_Resolves_Standard_Semantics_From_The_Final_Request_Provider() {
        var registry = new ResourceRegistry();
        registry.Add(new Schemata.Abstractions.Resource.ResourceAttribute<Student>(), []);
        var accessor = new HttpContextAccessor();
        var http = new Schemata.Resource.Http.Linking.ResourceLinkContributor(accessor);
        var protection = new EphemeralDataProtectionProvider();
        var protector = protection.CreateProtector(PageToken.ProtectionPurpose);
        var token = new PageToken { PageSize = 1, Skip = 1 }.ToString(protector);
        var context = new LinkContext(new ResourceCollectionTarget(typeof(Student)),
            new ListResultBase<Student, Student> { NextPageToken = token, TotalSize = 3 },
            registry.GetResource(typeof(Student)));
        Assert.Empty(http.GetLinks(context));
        var policy = new ResourceLinkPolicy(protection, Options.Create(new SchemataResourceOptions()));
        using var services = new ServiceCollection().AddSingleton(registry)
            .AddSingleton<IResourceLinkPolicy>(policy).AddTransient<ResourceLinkSemantics>().BuildServiceProvider();
        accessor.HttpContext = new DefaultHttpContext { RequestServices = services };
        try {
            Assert.Equal(new[] { "self", "next", "last" }, http.GetLinks(context).Select(link => link.Relation));
        } finally {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task Create_And_Update_Link_To_The_Actual_Readable_Resource() {
        using var client = _factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/v1/students", new { full_name = $"Links-{Guid.NewGuid():n}" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var resource = await created.Content.ReadFromJsonAsync<JsonElement>();
        var path = $"/v1/{resource.GetProperty("name").GetString()}";
        using var updated = await client.PatchAsJsonAsync(path, new { full_name = "Linked", update_mask = "full_name" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        foreach (var response in new[] { created, updated }) {
            var links = Links(response);
            Assert.Equal(new[] { "self", "canonical", "related" }, links.Select(link => link.Rel));
            Assert.All(links.Where(link => link.Rel is "self" or "canonical"),
                link => Assert.EndsWith(path, link.Target, StringComparison.Ordinal));
            var notes = Assert.Single(links, link => link.Rel == "related");
            Assert.EndsWith($"{path}/notes", notes.Target, StringComparison.Ordinal);
        }
        using var fetched = await client.GetAsync(Links(updated).Single(link => link.Rel == "canonical").Target);
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal("Linked", (await fetched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("full_name").GetString());
    }

    [Fact]
    public async Task List_Emits_Self_Next_And_Second_Page_Navigation() {
        var client = _factory.CreateClient();
        var name   = $"Links{Guid.NewGuid():n}";
        for (var i = 0; i < 2; i++) {
            var created = await client.PostAsync("/v1/students",
                new StringContent(JsonSerializer.Serialize(new { full_name = name }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var query    = "/v1/students?filter=" + Uri.EscapeDataString($"full_name=\"{name}\"") + "&page_size=1";
        var response = await client.GetAsync(query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var first = Links(response);
        var self  = Assert.Single(first, link => link.Rel == "self");
        Assert.Contains(name, self.Target);
        Assert.Contains("page_size=1", self.Target);

        var next = Assert.Single(first, link => link.Rel == "next");
        Assert.Contains("page_token=", next.Target);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var nextPageToken = body.GetProperty("next_page_token").GetString();
        Assert.False(string.IsNullOrEmpty(nextPageToken));
        Assert.Contains("page_token=" + Uri.EscapeDataString(nextPageToken!), next.Target);

        var last = Assert.Single(first, link => link.Rel == "last");
        Assert.Contains("page_token=", last.Target);

        var secondResponse = await client.GetAsync(next.Target);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = Links(secondResponse);

        var firstLink = Assert.Single(second, link => link.Rel == "first");
        Assert.Contains("page_token=", firstLink.Target);
        var replayed = await client.GetAsync(firstLink.Target);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.Single((await replayed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("students").EnumerateArray());

        var previous = Assert.Single(second, link => link.Rel == "prev");
        Assert.Contains("page_token=", previous.Target);
        Assert.DoesNotContain(second, link => link.Rel == "next");
        Assert.DoesNotContain(second, link => link.Rel == "last");
    }

    [Fact]
    public async Task Get_Emits_Self_Canonical_And_Child_Collections() {
        var client   = _factory.CreateClient();
        var created  = await client.PostAsync("/v1/students",
            new StringContent("""{"full_name":"LinkTarget"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body     = await created.Content.ReadFromJsonAsync<JsonElement>();
        var name     = Assert.IsType<string>(body.GetProperty("name").GetString());

        var response = await client.GetAsync($"/v1/{name}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var links = Links(response);
        var self  = Assert.Single(links, link => link.Rel == "self");
        Assert.EndsWith($"/v1/{name}", self.Target);

        var canonical = Assert.Single(links, link => link.Rel == "canonical");
        Assert.EndsWith($"/v1/{name}", canonical.Target);

        var notes = Assert.Single(links, link => link.Rel == "related" && link.Title == "Notes");
        Assert.EndsWith($"/v1/{name}/notes", notes.Target);
    }

    [Fact]
    public async Task Unusual_Names_Produce_Parsable_Links() {
        var raw = "课程 note 100%";
        using (var scope = _factory.Services.CreateScope()) {
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            database.Students.Add(new Student {
                Uid = Guid.NewGuid(), Name = raw, CanonicalName = $"students/{raw}", FullName = "Encoded",
            });
            await database.SaveChangesAsync();
        }

        var response = await _factory.CreateClient().GetAsync("/v1/students/" + Uri.EscapeDataString(raw));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var canonical = Assert.Single(Links(response), link => link.Rel == "canonical");
        Assert.Contains("%20", canonical.Target);
        Assert.Contains("%25", canonical.Target);
    }

    [Fact]
    public async Task Create_Self_Identifies_The_Written_Resource() {
        var created = await _factory.CreateClient().PostAsync("/v1/students",
            new StringContent("""{"full_name":"CreateSelf"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var links     = Links(created);
        var self      = Assert.Single(links, link => link.Rel == "self");
        var canonical = Assert.Single(links, link => link.Rel == "canonical");
        Assert.Equal(canonical.Target, self.Target);
        Assert.DoesNotContain("/v1/students?", self.Target);
    }

    [Fact]
    public async Task Per_Resource_Estimated_Total_Suppresses_Last_Link() {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("CountEstimator", "true"));
        var       suffix  = Guid.NewGuid().ToString("n");
        using (var scope = factory.Services.CreateScope()) {
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            database.EstimatedThings.AddRange(Thing($"estimated-{suffix}-a"), Thing($"estimated-{suffix}-b"));
            await database.SaveChangesAsync();
        }

        var response = await factory.CreateClient().GetAsync("/v1/estimatedThings?page_size=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("total_size").GetInt32());

        var links = Links(response);
        Assert.Single(links, link => link.Rel == "next");
        Assert.DoesNotContain(links, link => link.Rel == "last");
    }

    [Fact]
    public async Task Global_Estimated_Total_Suppresses_Last_Link() {
        using var factory = _factory.WithWebHostBuilder(builder => {
            builder.UseSetting("CountEstimator", "true");
            builder.ConfigureServices(services => services.PostConfigure<SchemataResourceOptions>(
                options => options.TotalSize = TotalSizeMode.Estimated));
        });
        var name = $"GlobalEstimated{Guid.NewGuid():n}";
        const int age = 12_345;
        using (var scope = factory.Services.CreateScope()) {
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            for (var i = 0; i < 2; i++) {
                var key = $"{name}-{i}";
                database.Students.Add(new Student {
                    Uid = Guid.NewGuid(), Name = key, CanonicalName = $"students/{key}", FullName = name, Age = age,
                });
            }

            await database.SaveChangesAsync();
        }

        var query = "/v1/students?filter=" + Uri.EscapeDataString($"age={age}") + "&order_by=name&page_size=1";
        var response = await factory.CreateClient().GetAsync(query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("total_size").GetInt32());
        Assert.Equal($"students/{name}-0", Assert.Single(body.GetProperty("students").EnumerateArray()).GetProperty("name").GetString());

        var links = Links(response);
        Assert.Single(links, link => link.Rel == "next");
        Assert.DoesNotContain(links, link => link.Rel == "last");

        var nameQuery = "/v1/students?filter=" + Uri.EscapeDataString($"full_name=\"{name}\"") + "&page_size=1";
        using var filtered = await factory.CreateClient().GetAsync(nameQuery);
        Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
        var filteredBody = await filtered.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, filteredBody.GetProperty("total_size").GetInt32());
        Assert.Equal(name, Assert.Single(filteredBody.GetProperty("students").EnumerateArray()).GetProperty("full_name").GetString());
        var filteredLinks = Links(filtered);
        Assert.Single(filteredLinks, link => link.Rel == "next");
        Assert.DoesNotContain(filteredLinks, link => link.Rel == "last");
    }

    [Fact]
    public async Task Missing_Resource_Has_No_Link_Header() {
        var response = await _factory.CreateClient().GetAsync("/v1/students/missing-link-target");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains(LinkHeader.Name));
    }

    private static EstimatedThing Thing(string name) => new() {
        Uid = Guid.NewGuid(), Name = name, CanonicalName = $"estimatedThings/{name}", Label = name,
    };

    private static IReadOnlyList<WebLink> Links(HttpResponseMessage response) {
        Assert.True(response.Headers.TryGetValues(LinkHeader.Name, out var values), "The response carries no Link header.");
        return LinkHeader.Parse(string.Join(", ", values), response.RequestMessage!.RequestUri);
    }
}
