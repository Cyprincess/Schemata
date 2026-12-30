using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Foundation;
using Schemata.Identity.Scim.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Stores;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Identity.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimProviderLifecycleShould
{
    private const string Users = "/scim/v2/Users";
    private const string Groups = "/scim/v2/Groups";

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task One_Scope_Provisions_A_User_And_Its_Group_After_A_Rolled_Back_User_Create(string provider) {
        using var factory = new WebAppFactory($"Provider{provider}BindingFailure");
        using var client = Client(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var handlers = services.GetServices<IScimResourceHandler>().ToDictionary(handler => handler.ResourceType.Name);
        var userHandler = handlers["User"];
        var groupHandler = handlers["Group"];
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scim_domain", "domain-a")]));
        var userInput = new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema),
            ["userName"] = "Scoped.User",
            ["externalId"] = "fail-binding",
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => userHandler.CreateAsync(userInput, principal, default));
        Assert.Equal("The binding write failed.", error.Message);
        userInput["externalId"] = "same-external-id";
        var user = await userHandler.CreateAsync(userInput, principal, default);

        var accessor = services.GetRequiredService<IHttpContextAccessor>();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("scim.example.test");
        accessor.HttpContext = context;
        string? groupId;
        try {
            var group = await groupHandler.CreateAsync(new JsonObject {
                ["schemas"] = new JsonArray(ScimConstants.GroupSchema),
                ["displayName"] = "Scoped group",
                ["externalId"] = "same-external-id",
                ["members"] = new JsonArray(new JsonObject { ["value"] = user.Id }),
            }, principal, default);
            groupId = group.Id;
        } finally {
            accessor.HttpContext = null;
        }

        using var reloadedUser = await client.GetAsync($"{Users}/{user.Id}");
        using var reloadedGroup = await client.GetAsync($"{Groups}/{groupId}");
        Assert.Equal(HttpStatusCode.OK, reloadedUser.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reloadedGroup.StatusCode);
        var userJson = await JsonAsync(reloadedUser);
        var groupJson = await JsonAsync(reloadedGroup);
        Assert.Equal("same-external-id", userJson.GetProperty("externalId").GetString());
        Assert.Equal("same-external-id", groupJson.GetProperty("externalId").GetString());
        Assert.Equal(user.Id, Assert.Single(groupJson.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());
    }

    [Fact]
    public async Task User_And_Group_Provisioning_Use_The_Stores_Selected_By_Their_Managers() {
        using var original = new WebAppFactory();
        using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.Replace(ServiceDescriptor.Scoped(_ => Mock.Of<IUserStore<SchemataUser>>()));
            services.Replace(ServiceDescriptor.Scoped(_ => Mock.Of<IRoleStore<SchemataRole>>()));
            services.AddScoped(scope => ActivatorUtilities.CreateInstance<SchemataUserManager<SchemataUser>>(scope,
                ActivatorUtilities.CreateInstance<SchemataUserStore<SchemataUser, SchemataRole, SchemataUserClaim, SchemataUserRole,
                    SchemataUserLogin, SchemataUserToken, SchemataRoleClaim>>(scope)));
            services.AddScoped(scope => ActivatorUtilities.CreateInstance<SchemataRoleManager<SchemataRole>>(scope,
                ActivatorUtilities.CreateInstance<SchemataRoleStore<SchemataRole, SchemataRoleClaim, SchemataUserRole>>(scope)));
        }));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
        client.DefaultRequestHeaders.Add("X-Test-Domain", "domain-a");
        var user = await CreateUserAsync(client, "Manager.User", externalId: "managed-user");
        var userId = user.GetProperty("id").GetString()!;
        var group = await CreateGroupAsync(client, "Manager group", "managed-group", Member(userId));
        var groupId = group.GetProperty("id").GetString();

        using var reloaded = await client.GetAsync($"{Groups}/{groupId}");
        Assert.Equal(HttpStatusCode.OK, reloaded.StatusCode);
        var loadedGroup = await JsonAsync(reloaded);
        Assert.Equal("managed-group", loadedGroup.GetProperty("externalId").GetString());
        Assert.Equal(userId, Assert.Single(loadedGroup.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());

        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        var persisted = await manager.FindByNameAsync("manager.user");
        Assert.NotNull(persisted);
        Assert.Equal(userId, persisted.Uid.ToString());
        Assert.Equal("Manager group", Assert.Single(await manager.GetRolesAsync(persisted)));
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Derived_Users_And_Groups_Share_Native_Manager_State(string provider) {
        using var factory = new WebAppFactory($"Provider{provider}");
        using var client = Client(factory);
        using var other = Client(factory, "domain-b");
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        using (var challenge = await anonymous.GetAsync(Users)) {
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            var header = Assert.Single(challenge.Headers.WwwAuthenticate);
            Assert.Equal("Bearer", header.Scheme);
            Assert.Equal("realm=\"scim-test\"", header.Parameter);
            Assert.Null(challenge.Headers.Location);
            Assert.Equal("401", (await JsonAsync(challenge)).GetProperty("status").GetString());
        }

        using (var discovery = await client.GetAsync("/scim/v2/ServiceProviderConfig")) {
            var root = await JsonAsync(discovery);
            Assert.True(root.GetProperty("patch").GetProperty("supported").GetBoolean());
            Assert.True(root.GetProperty("filter").GetProperty("supported").GetBoolean());
            Assert.False(root.GetProperty("bulk").GetProperty("supported").GetBoolean());
            Assert.False(root.GetProperty("sort").GetProperty("supported").GetBoolean());
            Assert.False(root.GetProperty("etag").GetProperty("supported").GetBoolean());
        }
        using (var schema = await client.GetAsync($"/scim/v2/Schemas/{Uri.EscapeDataString(ScimConstants.UserSchema)}")) {
            var attributes = (await JsonAsync(schema)).GetProperty("attributes").EnumerateArray()
                .ToDictionary(attribute => attribute.GetProperty("name").GetString()!);
            Assert.Equal("string", attributes["userName"].GetProperty("type").GetString());
            Assert.False(attributes["userName"].GetProperty("caseExact").GetBoolean());
            Assert.Equal("boolean", attributes["active"].GetProperty("type").GetString());
            Assert.Equal(ScimConstants.ReadOnly, attributes["groups"].GetProperty("mutability").GetString());
            Assert.False(attributes.ContainsKey("password"));
        }

        var created = await CreateUserAsync(client, "Ｐｒｏｖｉｄｅｒ", "Original", "shared-external", false);
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("shared-external", created.GetProperty("externalId").GetString());
        AssertRedacted(created);
        var second = await CreateUserAsync(client, "Second.Provider", "Second", "second-external");
        var secondId = second.GetProperty("id").GetString()!;
        var foreign = await CreateUserAsync(other, "Foreign.Provider", externalId: "shared-external");
        Assert.NotEqual(id, foreign.GetProperty("id").GetString());

        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
            var stored = await manager.FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.Equal("provider", stored.NormalizedUserName);
            Assert.False(string.IsNullOrWhiteSpace(stored.Name));
            Assert.False(stored.AdministrativelyActive);
            Assert.True((await manager.AddPasswordAsync(stored, "Provider-admission-1")).Succeeded);
            var signIn = scope.ServiceProvider.GetRequiredService<SchemataSignInManager<CustomUser>>();
            var denied = await signIn.CheckPasswordSignInAsync(stored, "Provider-admission-1", false);
            Assert.True(denied.IsNotAllowed);
            stored.DisplayName = "Native manager";
            stored.DirectoryLabel = "custom-column";
            Assert.True((await manager.UpdateAsync(stored)).Succeeded);
        }
        using (var read = await client.GetAsync($"{Users}/{id}")) {
            Assert.Equal("Native manager", (await JsonAsync(read)).GetProperty("displayName").GetString());
        }

        using (var page = await client.GetAsync($"{Users}?startIndex=2&count=1")) {
            var root = await JsonAsync(page);
            Assert.Equal(2, root.GetProperty("totalResults").GetInt32());
            Assert.Equal(2, root.GetProperty("startIndex").GetInt32());
            Assert.Equal(1, root.GetProperty("itemsPerPage").GetInt32());
            Assert.Single(root.GetProperty("Resources").EnumerateArray());
        }
        using (var otherPage = await other.GetAsync(Users)) {
            var root = await JsonAsync(otherPage);
            Assert.Equal(1, root.GetProperty("totalResults").GetInt32());
            Assert.Single(root.GetProperty("Resources").EnumerateArray());
        }
        using (var filtered = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("USERNAME eq \"PROVIDER\"")}&attributes=userName")) {
            var root = await JsonAsync(filtered);
            Assert.Equal(1, root.GetProperty("totalResults").GetInt32());
            var resource = Assert.Single(root.GetProperty("Resources").EnumerateArray());
            Assert.Equal("Ｐｒｏｖｉｄｅｒ", resource.GetProperty("userName").GetString());
            Assert.False(resource.TryGetProperty("displayName", out _));
        }

        using (var patched = await client.PatchAsync($"{Users}/{id}", Patch(
            Operation("replace", "displayName", "SCIM patched"),
            Operation("replace", "active", true)))) {
            var root = await JsonAsync(patched);
            Assert.Equal(id, root.GetProperty("id").GetString());
            Assert.True(root.GetProperty("active").GetBoolean());
            AssertRedacted(root);
        }
        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
            var stored = await manager.FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.Equal("SCIM patched", stored.DisplayName);
            Assert.Equal("custom-column", stored.DirectoryLabel);
            Assert.True(stored.AdministrativelyActive);
            var signIn = scope.ServiceProvider.GetRequiredService<SchemataSignInManager<CustomUser>>();
            Assert.True((await signIn.CheckPasswordSignInAsync(stored, "Provider-admission-1", false)).Succeeded);
        }

        var groupFirst = await CreateUserAsync(client, "Group.Member.First");
        var groupSecond = await CreateUserAsync(client, "Group.Member.Second");
        var groupFirstId = groupFirst.GetProperty("id").GetString()!;
        var groupSecondId = groupSecond.GetProperty("id").GetString()!;
        var group = await CreateGroupAsync(client, "Provider group", "group-external", Member(groupFirstId));
        var groupId = group.GetProperty("id").GetString()!;
        using (var scope = factory.Services.CreateScope()) {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>();
            var role = await roles.FindByIdAsync(groupId);
            Assert.NotNull(role);
            Assert.IsType<ProviderRole>(role);
            role.DisplayName = "Native role";
            Assert.True((await roles.UpdateAsync(role)).Succeeded);
        }
        using (var read = await client.GetAsync($"{Groups}/{groupId}")) {
            Assert.Equal("Native role", (await JsonAsync(read)).GetProperty("displayName").GetString());
        }

        using (var patched = await client.PatchAsync($"{Groups}/{groupId}", Patch(
            new Dictionary<string, object?> { ["op"] = "remove", ["path"] = $"members[value eq \"{groupFirstId}\"]" },
            Operation("add", "members", new[] { Member(groupSecondId) }),
            Operation("replace", "displayName", "SCIM group")))) {
            var root = await JsonAsync(patched);
            Assert.Equal(groupId, root.GetProperty("id").GetString());
            Assert.Equal(groupSecondId, Assert.Single(root.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());
        }
        using (var former = await client.GetAsync($"{Users}/{groupFirstId}")) {
            Assert.Empty((await JsonAsync(former)).GetProperty("groups").EnumerateArray());
        }
        using (var current = await client.GetAsync($"{Users}/{groupSecondId}")) {
            Assert.Equal(groupId, Assert.Single((await JsonAsync(current)).GetProperty("groups").EnumerateArray())
                .GetProperty("value").GetString());
        }
        using (var scope = factory.Services.CreateScope()) {
            var role = await scope.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>().FindByIdAsync(groupId);
            Assert.NotNull(role);
            Assert.Equal("SCIM group", role.DisplayName);
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataUserRole>>().CountAsync(query => query));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Groups}/{groupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Users}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Users}/{secondId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Users}/{groupFirstId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Users}/{groupSecondId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync($"{Users}/{foreign.GetProperty("id").GetString()}")).StatusCode);
        using var verification = factory.Services.CreateScope();
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<SchemataUserRole>>().CountAsync(query => query));
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(query => query));
        Assert.Null(await verification.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>().FindByIdAsync(groupId));
        Assert.Null(await verification.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>().FindByIdAsync(id));
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Failed_Writes_And_Stale_Native_Updates_Preserve_Both_Views(string provider) {
        using var factory = new WebAppFactory($"Provider{provider}BindingFailure");
        using var client = Client(factory);
        var created = await CreateUserAsync(client, "Concurrency.Provider", "Original", "before-external");
        var id = created.GetProperty("id").GetString()!;

        using (var firstScope = factory.Services.CreateScope())
        using (var secondScope = factory.Services.CreateScope()) {
            var firstManager = firstScope.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
            var secondManager = secondScope.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
            var first = await firstManager.FindByIdAsync(id);
            var second = await secondManager.FindByIdAsync(id);
            Assert.NotNull(first);
            Assert.NotNull(second);
            first.DisplayName = "Concurrent winner";
            second.DisplayName = "Stale loser";
            Assert.True((await firstManager.UpdateAsync(first)).Succeeded);
            IdentityResult? stale = null;
            var conflict = await Record.ExceptionAsync(async () => stale = await secondManager.UpdateAsync(second));
            if (conflict is not null) {
                Assert.IsType<AbortedException>(conflict);
            } else {
                Assert.NotNull(stale);
                Assert.False(stale.Succeeded);
                Assert.Contains(stale.Errors, error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
            }
        }

        using (var response = await client.PatchAsync($"{Users}/{id}", Patch(
            Operation("replace", "displayName", "Rolled back"),
            Operation("replace", "externalId", "fail-binding")))) {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        using (var read = await client.GetAsync($"{Users}/{id}")) {
            var root = await JsonAsync(read);
            Assert.Equal("Concurrent winner", root.GetProperty("displayName").GetString());
            Assert.Equal("before-external", root.GetProperty("externalId").GetString());
        }
        using var verification = factory.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>().FindByIdAsync(id);
        Assert.NotNull(stored);
        Assert.Equal("Concurrent winner", stored.DisplayName);
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Failed_Group_Membership_Rolls_Back_Role_Binding_And_Links(string provider) {
        using var factory = new WebAppFactory($"Provider{provider}MembershipFailure");
        using var client = Client(factory);
        var first = await CreateUserAsync(client, "Group.Rollback.First");
        var second = await CreateUserAsync(client, "Group.Rollback.Second");
        var third = await CreateUserAsync(client, "Group.Rollback.Third");
        var firstId = first.GetProperty("id").GetString()!;
        var group = await CreateGroupAsync(client, "Original group", "before-group", Member(firstId));
        var groupId = group.GetProperty("id").GetString()!;

        using var response = await client.PatchAsync($"{Groups}/{groupId}", Patch(
            Operation("replace", "displayName", "Changed group"),
            Operation("replace", "externalId", "after-group"),
            Operation("add", "members", new[] {
                Member(second.GetProperty("id").GetString()!),
                Member(third.GetProperty("id").GetString()!),
            })));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        using (var read = await client.GetAsync($"{Groups}/{groupId}")) {
            var root = await JsonAsync(read);
            Assert.Equal("Original group", root.GetProperty("displayName").GetString());
            Assert.Equal("before-group", root.GetProperty("externalId").GetString());
            Assert.Equal(firstId, Assert.Single(root.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());
        }
        using var verification = factory.Services.CreateScope();
        var role = await verification.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>().FindByIdAsync(groupId);
        Assert.NotNull(role);
        Assert.Equal("Original group", role.DisplayName);
        var users = verification.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
        var original = await users.FindByIdAsync(firstId);
        Assert.NotNull(original);
        var repository = verification.ServiceProvider.GetRequiredService<IRepository<SchemataUserRole>>();
        var link = await repository.SingleOrDefaultAsync(query => query);
        Assert.NotNull(link);
        Assert.Equal(original.CanonicalName, link.UserId);
        Assert.Equal(role.CanonicalName, link.RoleId);
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Unsupported_Profile_Boundaries_Are_Provider_Independent(string provider) {
        using var factory = new WebAppFactory($"Provider{provider}");
        using var client = Client(factory);
        const string secret = "newman-secret-not-for-output";
        using (var password = await client.PostAsync(Users, Json(new {
            schemas = new[] { ScimConstants.UserSchema }, userName = "Password.Provider", password = secret,
        }))) {
            var content = await password.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, password.StatusCode);
            Assert.DoesNotContain(secret, content, StringComparison.Ordinal);
        }
        using (var nested = await client.PostAsync(Groups, Json(new {
            schemas = new[] { ScimConstants.GroupSchema }, displayName = "Nested",
            members = new[] { Member(Guid.NewGuid().ToString(), "Group") },
        }))) {
            Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);
        }
        using (var bulk = await client.PostAsync("/scim/v2/Bulk", Json(new { }))) {
            Assert.Equal(HttpStatusCode.NotImplemented, bulk.StatusCode);
        }
        using (var sorted = await client.GetAsync($"{Users}?sortBy=userName")) {
            Assert.Equal(HttpStatusCode.NotImplemented, sorted.StatusCode);
        }
        using (var enterprise = await client.GetAsync($"/scim/v2/Schemas/{Uri.EscapeDataString(ScimConstants.EnterpriseUserSchema)}")) {
            Assert.Equal(HttpStatusCode.NotFound, enterprise.StatusCode);
        }
        using (var events = await client.GetAsync("/scim/v2/Events")) {
            Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);
        }
        using (var cursor = await client.GetAsync($"{Users}?cursor=opaque")) {
            Assert.Equal(HttpStatusCode.OK, cursor.StatusCode);
            Assert.Equal(1, (await JsonAsync(cursor)).GetProperty("startIndex").GetInt32());
            Assert.False(cursor.Headers.Contains("ETag"));
        }
    }

    [Fact]
    public async Task Invalid_Intermediate_Patch_Does_Not_Persist_A_Later_Valid_Value() {
        using var factory = new WebAppFactory("ProviderEfCore");
        using var client = Client(factory);
        var id = (await CreateUserAsync(client, "Atomic-Patch", "Unchanged", "original-external")).GetProperty("id").GetString()!;

        using var rejected = await client.PatchAsync($"{Users}/{id}", Patch(
            Operation("replace", "externalId", "changed-external"),
            Operation("replace", "active", "false"),
            Operation("replace", "active", false)));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(ScimConstants.InvalidValue, (await JsonAsync(rejected)).GetProperty("scimType").GetString());

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var user = await services.GetRequiredService<UserManager<CustomUser>>().FindByIdAsync(id);
        Assert.NotNull(user);
        Assert.True(user.AdministrativelyActive);
        var binding = await services.GetRequiredService<IRepository<ScimProvisioningBinding>>()
            .SingleOrDefaultAsync(q => q.Where(row => row.EntityUid == user.Uid));
        Assert.Equal("original-external", binding?.ExternalId);
    }

    [Theory]
    [InlineData(Users, ScimConstants.UserSchema, "User")]
    [InlineData(Groups, ScimConstants.GroupSchema, "Group")]
    public async Task Primary_Veto_Rejects_Create_Update_And_Delete_And_Preserves_Bindings(string path, string schema, string type) {
        using var factory = new WebAppFactory("ProviderEfCoreVeto");
        using var client = Client(factory);
        var initial = new { schemas = new[] { schema }, userName = "original", displayName = "Original", externalId = "original-key" };

        using var rejectedCreate = await client.PostAsync(path, Json(new {
            schemas = new[] { schema }, userName = "rejected", displayName = "Vetoed", externalId = "rejected-key",
        }));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedCreate.StatusCode);

        using var created = await client.PostAsync(path, Json(initial));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("id").GetString()!;
        using var rejectedUpdate = await client.PatchAsync($"{path}/{id}", Patch(
            Operation("replace", "displayName", "Vetoed"),
            Operation("replace", "externalId", "changed-key")));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedUpdate.StatusCode);

        using (var scope = factory.Services.CreateScope()) {
            var bindings = scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>();
            Assert.Equal("original-key", (await bindings.SingleOrDefaultAsync(q => q.Where(b => b.ResourceType == type)))?.ExternalId);
            if (type == "User") {
                var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<CustomUser>>();
                var stored = await manager.FindByIdAsync(id);
                Assert.NotNull(stored);
                Assert.Equal("Original", stored.DisplayName);
                Assert.Null(await manager.FindByNameAsync("rejected"));
            } else {
                var manager = scope.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>();
                var stored = await manager.FindByIdAsync(id);
                Assert.NotNull(stored);
                Assert.Equal("Original", stored.DisplayName);
            }
        }

        factory.Services.GetRequiredService<MutationVeto>().Delete = true;
        using var rejectedDelete = await client.DeleteAsync($"{path}/{id}");
        Assert.Equal(HttpStatusCode.BadRequest, rejectedDelete.StatusCode);
        using var read = await client.GetAsync($"{path}/{id}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("original-key", (await JsonAsync(read)).GetProperty("externalId").GetString());
    }

    [Fact]
    public async Task Native_User_And_Role_Deletion_Release_Their_ExternalIds() {
        using var factory = new WebAppFactory("ProviderEfCore");
        using var client = Client(factory);
        var userId = (await CreateUserAsync(client, "native-delete", externalId: "reusable-user")).GetProperty("id").GetString()!;
        var groupId = (await CreateGroupAsync(client, "Native delete", "reusable-group", Member(userId))).GetProperty("id").GetString()!;

        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<CustomUser>>();
            var user = await manager.FindByIdAsync(userId);
            Assert.NotNull(user);
            Assert.True((await manager.DeleteAsync(user)).Succeeded);
        }
        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<RoleManager<ProviderRole>>();
            var role = await manager.FindByIdAsync(groupId);
            Assert.NotNull(role);
            Assert.True((await manager.DeleteAsync(role)).Succeeded);
        }

        var replacementUser = await CreateUserAsync(client, "replacement-user", externalId: "reusable-user");
        var replacementGroup = await CreateGroupAsync(client, "Replacement group", "reusable-group");
        Assert.NotEqual(userId, replacementUser.GetProperty("id").GetString());
        Assert.NotEqual(groupId, replacementGroup.GetProperty("id").GetString());
    }

    private static HttpClient Client(WebAppFactory factory, string domain = "domain-a") {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
        client.DefaultRequestHeaders.Add("X-Test-Domain", domain);
        return client;
    }

    private static async Task<JsonElement> CreateUserAsync(
        HttpClient client,
        string userName,
        string? displayName = null,
        string? externalId = null,
        bool? active = null
    ) {
        using var response = await client.PostAsync(Users, Json(new {
            schemas = new[] { ScimConstants.UserSchema }, userName, displayName, externalId = externalId ?? $"external-{userName}", active,
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await JsonAsync(response);
    }

    private static async Task<JsonElement> CreateGroupAsync(HttpClient client, string displayName, string externalId, params object[] members) {
        using var response = await client.PostAsync(Groups, Json(new {
            schemas = new[] { ScimConstants.GroupSchema }, displayName, externalId, members,
        }));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await JsonAsync(response);
    }

    private static Dictionary<string, object?> Member(string value, string type = "User") {
        return new() { ["value"] = value, ["type"] = type };
    }

    private static Dictionary<string, object?> Operation(string op, string path, object value) {
        return new() { ["op"] = op, ["path"] = path, ["value"] = value };
    }

    private static StringContent Patch(params object[] operations) {
        return Json(new { schemas = new[] { ScimConstants.PatchOpSchema }, Operations = operations });
    }

    private static StringContent Json(object body) {
        return new(JsonSerializer.Serialize(body), Encoding.UTF8, ScimConstants.MediaType);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static void AssertRedacted(JsonElement resource) {
        foreach (var field in new[] { "password", "passwordHash", "securityStamp", "concurrencyStamp", "accessToken" }) {
            Assert.False(resource.TryGetProperty(field, out _));
        }
    }
}
