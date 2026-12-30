using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Identity.Scim.Integration.Tests.Fixtures;
using Schemata.Scim;
using Xunit;

namespace Schemata.Identity.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimSurfaceShould
{
    [Fact]
    public async Task Discovery_Advertises_The_Identity_Protocol_Profile() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);

        using (var response = await client.GetAsync("/scim/v2/ServiceProviderConfig")) {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var root = await ReadJsonAsync(response);
            Assert.True(root.GetProperty("patch").GetProperty("supported").GetBoolean());
            Assert.True(root.GetProperty("filter").GetProperty("supported").GetBoolean());
            Assert.Equal(200, root.GetProperty("filter").GetProperty("maxResults").GetInt32());
            foreach (var capability in new[] { "changePassword", "sort", "etag", "bulk" }) {
                Assert.False(root.GetProperty(capability).GetProperty("supported").GetBoolean());
            }
        }

        using (var response = await client.GetAsync("/scim/v2/ResourceTypes")) {
            var root = await ReadJsonAsync(response);
            var resources = root.GetProperty("Resources").EnumerateArray().ToList();
            Assert.Equal(2, resources.Count);
            Assert.Contains(resources, resource => resource.GetProperty("name").GetString() == "User"
                && resource.GetProperty("endpoint").GetString() == "/Users"
                && resource.GetProperty("schema").GetString() == ScimConstants.UserSchema);
            Assert.Contains(resources, resource => resource.GetProperty("name").GetString() == "Group"
                && resource.GetProperty("endpoint").GetString() == "/Groups"
                && resource.GetProperty("schema").GetString() == ScimConstants.GroupSchema);
        }

        using (var response = await client.GetAsync("/scim/v2/Schemas")) {
            var ids = (await ReadJsonAsync(response)).GetProperty("Resources").EnumerateArray()
                                                      .Select(resource => resource.GetProperty("id").GetString()).ToList();
            Assert.Equal(5, ids.Count);
            Assert.Contains(ScimConstants.UserSchema, ids);
            Assert.Contains(ScimConstants.GroupSchema, ids);
            Assert.DoesNotContain(ScimConstants.EnterpriseUserSchema, ids);
        }
    }

    [Fact]
    public async Task User_Schema_Excludes_Secrets_And_Marks_Groups_ReadOnly() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);

        using var response = await client.GetAsync($"/scim/v2/Schemas/{Uri.EscapeDataString(ScimConstants.UserSchema)}");
        var attributes = (await ReadJsonAsync(response)).GetProperty("attributes").EnumerateArray()
                                                         .ToDictionary(attribute => attribute.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "active", "displayName", "externalId", "groups", "id", "meta", "schemas", "userName" },
            attributes.Keys.OrderBy(name => name, StringComparer.Ordinal));
        Assert.False(attributes.ContainsKey("password"));
        Assert.True(attributes["userName"].GetProperty("required").GetBoolean());
        Assert.Equal(ScimConstants.UniquenessServer, attributes["userName"].GetProperty("uniqueness").GetString());
        Assert.Equal(ScimConstants.ReadWrite, attributes["active"].GetProperty("mutability").GetString());
        Assert.Equal(ScimConstants.ReadOnly, attributes["groups"].GetProperty("mutability").GetString());
        Assert.All(attributes["groups"].GetProperty("subAttributes").EnumerateArray(),
            attribute => Assert.Equal(ScimConstants.ReadOnly, attribute.GetProperty("mutability").GetString()));
    }

    [Fact]
    public async Task Group_List_And_User_Search_Return_Empty_Collections_Without_Provisioned_Resources() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);

        using (var groups = await client.GetAsync("/scim/v2/Groups")) {
            Assert.Equal(HttpStatusCode.OK, groups.StatusCode);
            var groupList = await ReadJsonAsync(groups);
            Assert.Equal(0, groupList.GetProperty("totalResults").GetInt32());
            Assert.Empty(groupList.GetProperty("Resources").EnumerateArray());
        }

        using var search = await client.PostAsync("/scim/v2/Users/.search", JsonContent(new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.SearchRequestSchema },
        }));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var userList = await ReadJsonAsync(search);
        Assert.Equal(0, userList.GetProperty("totalResults").GetInt32());
        Assert.Empty(userList.GetProperty("Resources").EnumerateArray());
    }

    [Fact]
    public async Task Authentication_And_Write_Authorization_Are_Independent() {
        using (var factory = new WebAppFactory()) {
            using var anonymous = CreateClient(factory, authenticated: false);
            using var discovery = await anonymous.GetAsync("/scim/v2/ResourceTypes");
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
            using var users = await anonymous.GetAsync("/scim/v2/Users");
            Assert.Equal(HttpStatusCode.Unauthorized, users.StatusCode);
        }

        using (var factory = new WebAppFactory("Denied")) {
            using var client = CreateClient(factory);
            using var read = await client.GetAsync("/scim/v2/Users");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var payload = new Dictionary<string, object?> { ["userName"] = "Denied" };
            using var missingSchema = await client.PostAsync("/scim/v2/Users", JsonContent(payload));
            Assert.Equal(HttpStatusCode.Forbidden, missingSchema.StatusCode);
            AssertScimError(await ReadJsonAsync(missingSchema), "403");

            payload["schemas"] = new[] { ScimConstants.UserSchema };
            using var valid = await client.PostAsync("/scim/v2/Users", JsonContent(payload));
            Assert.Equal(HttpStatusCode.Forbidden, valid.StatusCode);
            AssertScimError(await ReadJsonAsync(valid), "403");
        }

        using (var factory = new WebAppFactory("Unprotected")) {
            using var anonymous = CreateClient(factory, authenticated: false);
            using var read = await anonymous.GetAsync("/scim/v2/Users");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            using var write = await anonymous.PostAsync("/scim/v2/Users", JsonContent(new Dictionary<string, object?> {
                ["schemas"] = new[] { ScimConstants.UserSchema },
                ["userName"] = "Anonymous-Unprotected",
            }));
            Assert.Equal(HttpStatusCode.Created, write.StatusCode);
        }
    }


    [Fact]
    public async Task Provision_And_List_Groups_Using_The_Selected_Role_Type() {
        using var factory = new WebAppFactory("CustomRole");
        using var client = CreateClient(factory);
        using var created = await client.PostAsync("/scim/v2/Users", JsonContent(new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.UserSchema },
            ["userName"] = "Custom-Role-Host",
        }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var group = await client.PostAsync("/scim/v2/Groups", JsonContent(new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.GroupSchema },
            ["displayName"] = "Custom Role Group",
        }));
        Assert.Equal(HttpStatusCode.Created, group.StatusCode);
        var id = (await ReadJsonAsync(group)).GetProperty("id").GetString();
        using var groups = await client.GetAsync("/scim/v2/Groups");
        Assert.Equal(HttpStatusCode.OK, groups.StatusCode);
        var list = await ReadJsonAsync(groups);
        Assert.Equal(1, list.GetProperty("totalResults").GetInt32());
        Assert.Equal(id, Assert.Single(list.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        using var schema = await client.GetAsync($"/scim/v2/Schemas/{Uri.EscapeDataString(ScimConstants.GroupSchema)}");
        Assert.Equal(HttpStatusCode.OK, schema.StatusCode);
        Assert.Equal(ScimConstants.GroupSchema, (await ReadJsonAsync(schema)).GetProperty("id").GetString());

        using var scope = factory.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<IRepository<CustomRole>>();
        var role = Assert.IsType<CustomRole>(await roles.SingleOrDefaultAsync(query =>
            query.Where(value => value.DisplayName == "Custom Role Group")));
        Assert.Equal(id, role.Uid.ToString());
    }

    private static HttpClient CreateClient(WebAppFactory factory, bool authenticated = true) {
        var client = factory.CreateClient();
        if (authenticated) {
            client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
        }
        return client;
    }

    private static StringContent JsonContent(object payload) {
        return new(JsonSerializer.Serialize(payload), Encoding.UTF8, ScimConstants.MediaType);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static void AssertScimError(JsonElement root, string status) {
        Assert.Equal(ScimConstants.ErrorSchema, root.GetProperty("schemas")[0].GetString());
        Assert.Equal(status, root.GetProperty("status").GetString());
    }
}
