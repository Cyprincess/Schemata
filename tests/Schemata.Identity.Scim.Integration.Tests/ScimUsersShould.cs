using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Identity.Scim.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Xunit;

namespace Schemata.Identity.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimUsersShould
{
    private const string Users = "/scim/v2/Users";

    [Fact]
    public async Task Complete_Lifecycle_Preserves_Uid_And_Commits_Bindings_And_Dependents() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var createdBody = await CreateUserAsync(client, "Ａｌｉｃｅ", "Alice Example", "external-1");
        var id = createdBody.GetProperty("id").GetString()!;
        Assert.Equal("Ａｌｉｃｅ", createdBody.GetProperty("userName").GetString());
        Assert.Equal("external-1", createdBody.GetProperty("externalId").GetString());
        Assert.False(createdBody.TryGetProperty("passwordHash", out _));
        Assert.False(createdBody.TryGetProperty("securityStamp", out _));
        Assert.False(createdBody.TryGetProperty("concurrencyStamp", out _));

        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByNameAsync("alice");
            Assert.NotNull(stored);
            Assert.Equal(id, stored.Uid.ToString());
            Assert.Equal("Ａｌｉｃｅ", stored.UserName);
            Assert.Equal("alice", stored.NormalizedUserName);
        }

        using (var filtered = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("userName eq \"ALICE\"")}")) {
            var result = await ReadJsonAsync(filtered);
            Assert.Equal(1, result.GetProperty("totalResults").GetInt32());
            Assert.Equal(id, result.GetProperty("Resources")[0].GetProperty("id").GetString());
        }

        using (var replaced = await client.PutAsync($"{Users}/{id}", UserContent("Alice-Renamed", "Renamed", true, "external-1"))) {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            var result = await ReadJsonAsync(replaced);
            Assert.Equal(id, result.GetProperty("id").GetString());
            Assert.Equal("Alice-Renamed", result.GetProperty("userName").GetString());
            Assert.Equal("Renamed", result.GetProperty("displayName").GetString());
        }

        using (var patched = await client.PatchAsync($"{Users}/{id}", PatchContent(
            Operation("replace", "displayName", "Patched"),
            Operation("replace", "active", false)))) {
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            var result = await ReadJsonAsync(patched);
            Assert.Equal(id, result.GetProperty("id").GetString());
            Assert.Equal("Patched", result.GetProperty("displayName").GetString());
            Assert.False(result.GetProperty("active").GetBoolean());
        }

        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.False(stored.AdministrativelyActive);
            Assert.True((await manager.SetAuthenticationTokenAsync(stored, "test", "dependent", "secret")).Succeeded);
        }

        using (var deleted = await client.DeleteAsync($"{Users}/{id}")) {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        using (var missing = await client.GetAsync($"{Users}/{id}")) {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using var verification = factory.Services.CreateScope();
        var services = verification.ServiceProvider;
        Assert.Equal(0, await services.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(q => q));
        Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataUserToken>>().CountAsync(q => q));
    }

    [Theory]
    [InlineData("co", " ")]
    [InlineData("sw", "ＡＬＩＣＥ ")]
    [InlineData("ew", " SMITH")]
    public async Task Username_Substrings_Allow_Partial_Userparts(string op, string value) {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Alice Smith");
        var id = created.GetProperty("id").GetString();
        var filter = $"userName {op} {JsonSerializer.Serialize(value)}";

        using var get = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString(filter)}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var getResult = await ReadJsonAsync(get);
        Assert.Equal(id, Assert.Single(getResult.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        using var post = await client.PostAsync($"{Users}/.search", new StringContent(JsonSerializer.Serialize(new {
            schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:SearchRequest" }, filter,
        }), Encoding.UTF8, "application/scim+json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var postResult = await ReadJsonAsync(post);
        Assert.Equal(id, Assert.Single(postResult.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Username_Equality_Rejects_A_Value_Out_Of_Profile_As_InvalidFilter() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var filter = Uri.EscapeDataString("userName eq \" leading\"");
        using var response = await client.GetAsync($"{Users}?filter={filter}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "400", ScimConstants.InvalidFilter);
    }

    [Fact]
    public async Task Username_Equality_Uses_The_Configured_Normalizer_In_Every_Predicate() {
        using var factory = new WebAppFactory("CustomNormalizer");
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "CaseUser");
        var id = created.GetProperty("id").GetString();

        foreach (var filter in new[] { "userName eq \"CaseUser\"", "userName eq \"CaseUser\" or active eq false" }) {
            using var response = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString(filter)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(id, Assert.Single((await ReadJsonAsync(response)).GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        }

        foreach (var filter in new[] { "userName eq \"caseuser\"", "userName eq \"caseuser\" or active eq false" }) {
            using var response = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString(filter)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty((await ReadJsonAsync(response)).GetProperty("Resources").EnumerateArray());
        }

        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        Assert.Equal(id, (await users.FindByNameAsync("CaseUser"))?.Uid.ToString());
        Assert.Null(await users.FindByNameAsync("caseuser"));
    }

    [Fact]
    public async Task Custom_Username_Comparison_Matches_Full_Names_And_Fragments_Without_Changing_Wire_Names() {
        using var factory = new WebAppFactory("FragmentNormalizer");
        using var client = CreateClient(factory);
        var matched = await CreateUserAsync(client, "Team_Blue");
        var id = matched.GetProperty("id").GetString();
        await CreateUserAsync(client, "Other_Green");

        foreach (var filter in new[] { "userName eq \"TEAM BLUE\"", "userName sw \"team \"", "userName co \"am_\"" }) {
            using var response = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString(filter)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var match = Assert.Single((await ReadJsonAsync(response)).GetProperty("Resources").EnumerateArray());
            Assert.Equal(id, match.GetProperty("id").GetString());
            Assert.Equal("Team_Blue", match.GetProperty("userName").GetString());
        }

        using var invalid = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("userName eq \"team \"")}");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        AssertScimError(await ReadJsonAsync(invalid), "400", ScimConstants.InvalidFilter);

        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        Assert.Equal(id, (await users.FindByNameAsync("TEAM BLUE"))?.Uid.ToString());
    }

    [Fact]
    public async Task External_Ids_Are_Independent_In_Each_Provisioning_Domain() {
        using var factory = new WebAppFactory();
        using var first = CreateClient(factory, domain: "domain-a");
        using var second = CreateClient(factory, domain: "domain-b");
        var alpha = await CreateUserAsync(first, "Domain-Alpha", externalId: "shared-external");
        var beta = await CreateUserAsync(second, "Domain-Beta", externalId: "shared-external");
        var alphaId = alpha.GetProperty("id").GetString()!;
        var betaId = beta.GetProperty("id").GetString()!;
        Assert.NotEqual(alphaId, betaId);

        using (var duplicate = await first.PostAsync(Users, UserContent("Domain-Duplicate", externalId: "shared-external"))) {
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            AssertScimError(await ReadJsonAsync(duplicate), "409", ScimConstants.Uniqueness);
        }

        using (var view = await second.GetAsync($"{Users}/{alphaId}")) {
            Assert.Equal(HttpStatusCode.NotFound, view.StatusCode);
        }

        using (var list = await second.GetAsync(Users)) {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var body = await ReadJsonAsync(list);
            Assert.Equal(1, body.GetProperty("totalResults").GetInt32());
            Assert.Equal(betaId, Assert.Single(body.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        }

        using (var view = await second.GetAsync($"{Users}/{betaId}")) {
            Assert.Equal("shared-external", (await ReadJsonAsync(view)).GetProperty("externalId").GetString());
        }
        using var scope = factory.Services.CreateScope();
        var bindings = await scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>()
                                  .ListAsync(q => q.OrderBy(binding => binding.ProvisioningDomain)).ToListAsync();
        Assert.Equal(2, bindings.Count);
        Assert.Equal(new[] { "domain-a", "domain-b" }, bindings.Select(binding => binding.ProvisioningDomain));
        Assert.All(bindings, binding => Assert.Equal("shared-external", binding.ExternalId));
    }

    [Fact]
    public async Task Matching_Names_Do_Not_Adopt_An_Existing_User() {
        using var factory = new WebAppFactory();
        Guid existingUid;
        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var existing = new SchemataUser { UserName = "Existing", DisplayName = "Shared Display" };
            Assert.True((await manager.CreateAsync(existing)).Succeeded);
            existingUid = existing.Uid;
        }

        using var client = CreateClient(factory);
        using var response = await client.PostAsync(Users, UserContent("existing", "Shared Display", externalId: "new-external"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "409", ScimConstants.Uniqueness);

        using var verification = factory.Services.CreateScope();
        var users = verification.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>();
        var stored = await users.SingleOrDefaultAsync(q => q.Where(user => user.Uid == existingUid));
        Assert.NotNull(stored);
        Assert.Equal("Existing", stored.UserName);
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(q => q));
    }

    [Fact]
    public async Task Provisioning_Issues_No_Credentials_And_Ignores_ReadOnly_Groups() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        using var created = await client.PostAsync(Users, UserContent(
            "No-Credentials", "Provisioned", true, id: "client-id",
            groups: new[] { new Dictionary<string, string> { ["value"] = "forged-group" } },
            meta: new Dictionary<string, object> { ["created"] = "2000-01-01T00:00:00Z" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.False(created.Headers.Contains("Set-Cookie"));
        var body = await ReadJsonAsync(created);
        var id = body.GetProperty("id").GetString()!;
        Assert.NotEqual("client-id", id);
        Assert.Equal(0, body.GetProperty("groups").GetArrayLength());
        Assert.NotEqual("2000-01-01T00:00:00Z", body.GetProperty("meta").GetProperty("created").GetString());
        foreach (var field in new[] { "password", "passwordHash", "securityStamp", "concurrencyStamp", "accessFailedCount", "emailConfirmed" }) {
            Assert.False(body.TryGetProperty(field, out _));
        }

        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        var stored = await manager.FindByIdAsync(id);
        Assert.NotNull(stored);
        Assert.Null(stored.PasswordHash);
        Assert.False(stored.EmailConfirmed);
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataUserToken>>().CountAsync(q => q));
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataUserLogin>>().CountAsync(q => q));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("nested")]
    public async Task Password_Writes_Are_Redacted_And_Rejected(string location) {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        const string secret = "do-not-echo-this-password";
        var payload = location == "password"
            ? new Dictionary<string, object?> { ["userName"] = "Secret-User", ["password"] = secret }
            : new Dictionary<string, object?> { ["userName"] = "Secret-User", ["meta"] = new Dictionary<string, object> { ["password"] = secret } };

        using var response = await client.PostAsync(Users, JsonContent(payload));
        var content = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(secret, content, StringComparison.Ordinal);
        AssertScimError(JsonDocument.Parse(content).RootElement, "400", ScimConstants.InvalidValue);

        using var list = await client.GetAsync(Users);
        Assert.Equal(0, (await ReadJsonAsync(list)).GetProperty("totalResults").GetInt32());
    }

    [Theory]
    [InlineData("password")]
    [InlineData("nested")]
    public async Task Password_Replaces_And_Patches_Are_Redacted_And_Rejected(string location) {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Replace-Patch-User", "Initial");
        var id = created.GetProperty("id").GetString()!;
        const string secret = "do-not-echo-this-password";

        var replacePayload = location == "password"
            ? new Dictionary<string, object?> { ["userName"] = "Replace-Patch-User", ["password"] = secret }
            : new Dictionary<string, object?> { ["userName"] = "Replace-Patch-User", ["meta"] = new Dictionary<string, object> { ["password"] = secret } };
        using (var replaced = await client.PutAsync($"{Users}/{id}", JsonContent(replacePayload))) {
            var content = await replaced.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, replaced.StatusCode);
            Assert.DoesNotContain(secret, content, StringComparison.Ordinal);
            AssertScimError(JsonDocument.Parse(content).RootElement, "400", ScimConstants.InvalidValue);
        }

        var patchOp = location == "password"
            ? new Dictionary<string, object?> { ["op"] = "replace", ["path"] = "password", ["value"] = secret }
            : new Dictionary<string, object?> { ["op"] = "add", ["value"] = new Dictionary<string, object> { ["password"] = secret } };
        using (var patched = await client.PatchAsync($"{Users}/{id}", PatchContent(patchOp))) {
            var content = await patched.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, patched.StatusCode);
            Assert.DoesNotContain(secret, content, StringComparison.Ordinal);
            AssertScimError(JsonDocument.Parse(content).RootElement, "400", ScimConstants.InvalidValue);
        }

        using var read = await client.GetAsync($"{Users}/{id}");
        Assert.Equal("Initial", (await ReadJsonAsync(read)).GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Administrative_Active_Rotates_Stamp_Without_Clearing_Lockout() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Administrative", active: false);
        var id = created.GetProperty("id").GetString()!;
        string? initialStamp;
        var lockout = DateTimeOffset.UtcNow.AddHours(2);
        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.False(stored.AdministrativelyActive);
            Assert.Null(stored.LockoutEnd);
            initialStamp = stored.SecurityStamp;
            stored.LockoutEnd = lockout;
            stored.PhoneNumber = "+15550001111";
            Assert.True((await manager.UpdateAsync(stored)).Succeeded);
        }

        using (var activated = await client.PutAsync($"{Users}/{id}", UserContent("Administrative", active: true))) {
            Assert.True((await ReadJsonAsync(activated)).GetProperty("active").GetBoolean());
        }

        string? activatedStamp;
        using (var scope = factory.Services.CreateScope()) {
            var stored = await scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>().FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.True(stored.AdministrativelyActive);
            Assert.Equal(lockout, stored.LockoutEnd);
            Assert.Equal("15550001111", stored.PhoneNumber);
            activatedStamp = stored.SecurityStamp;
            Assert.NotEqual(initialStamp, activatedStamp);
        }

        using var disabled = await client.PatchAsync($"{Users}/{id}", PatchContent(Operation("replace", "active", false)));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.False((await ReadJsonAsync(disabled)).GetProperty("active").GetBoolean());

        using var verification = factory.Services.CreateScope();
        var reloaded = await verification.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>().FindByIdAsync(id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded.AdministrativelyActive);
        Assert.Equal(lockout, reloaded.LockoutEnd);
        Assert.Equal("15550001111", reloaded.PhoneNumber);
        Assert.NotEqual(activatedStamp, reloaded.SecurityStamp);
    }

    [Theory]
    [InlineData("Ａｌｉｃｅ", "alice")]
    [InlineData("A\u030A", "å")]
    public async Task Duplicate_Normalized_Usernames_Conflict_Without_Changing_The_Original(string original, string duplicate) {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, original);
        var id = created.GetProperty("id").GetString()!;

        using var response = await client.PostAsync(Users, UserContent(duplicate));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "409", ScimConstants.Uniqueness);

        using var verification = factory.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>().FindByIdAsync(id);
        Assert.NotNull(stored);
        Assert.Equal(original, stored.UserName);
        Assert.Equal(1, await verification.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>().CountAsync(q => q));
    }

    [Fact]
    public async Task Missing_Store_Capability_Fails_Without_A_Partial_User() {
        using var factory = new WebAppFactory("MissingCapability");
        using var client = CreateClient(factory);

        using var response = await client.PostAsync(Users, UserContent("Unsupported"));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "500");

        using var scope = factory.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>().CountAsync(q => q));
    }

    [Theory]
    [InlineData("StaleIdentityEfCore")]
    [InlineData("StaleIdentityLinqToDb")]
    public async Task A_Stale_User_Patch_Is_Not_A_Uniqueness_Error_And_Preserves_The_Binding(string environment) {
        using var factory = new WebAppFactory(environment);
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Concurrent", "Original", "before-binding");
        var uid = Guid.Parse(created.GetProperty("id").GetString()!);

        using var response = await client.PatchAsync($"{Users}/{uid}", PatchContent(
            Operation("replace", "displayName", "Stale"),
            Operation("replace", "externalId", "stale-binding")));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "409");

        using var verification = factory.Services.CreateScope();
        var services = verification.ServiceProvider;
        var stored = await services.GetRequiredService<IRepository<SchemataUser>>().FindAsync([uid]);
        Assert.NotNull(stored);
        Assert.Equal("Original", stored.DisplayName);
        var binding = Assert.Single(await services.GetRequiredService<IRepository<ScimProvisioningBinding>>()
            .ListAsync(query => query).ToListAsync());
        Assert.Equal(uid, binding.EntityUid);
        Assert.Equal("before-binding", binding.ExternalId);
    }

    [Fact]
    public async Task A_Post_Commit_Abort_Does_Not_Undo_The_User_Or_Its_Binding() {
        using var factory = new WebAppFactory("PostCommitAbort");
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Committed", "Original", "before-binding");
        var id = created.GetProperty("id").GetString()!;

        using var response = await client.PatchAsync($"{Users}/{id}", PatchContent(
            Operation("replace", "displayName", "Changed"),
            Operation("replace", "externalId", "after-binding")));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertScimError(await ReadJsonAsync(response), "409");

        using var read = await client.GetAsync($"{Users}/{id}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var stored = await ReadJsonAsync(read);
        Assert.Equal("Changed", stored.GetProperty("displayName").GetString());
        Assert.Equal("after-binding", stored.GetProperty("externalId").GetString());
    }

    [Fact]
    public async Task Binding_Failure_Rolls_Back_Every_Patch_Change() {
        using var factory = new WebAppFactory("BindingFailure");
        using var client = CreateClient(factory);
        var created = await CreateUserAsync(client, "Rollback", "Original");
        var id = created.GetProperty("id").GetString()!;

        using var response = await client.PatchAsync($"{Users}/{id}", PatchContent(
            Operation("replace", "displayName", "Changed"),
            Operation("replace", "externalId", "fail-binding")));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>().FindByIdAsync(id);
        Assert.NotNull(stored);
        Assert.Equal("Original", stored.DisplayName);
        var binding = Assert.Single(await scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().ListAsync(q => q).ToListAsync());
        Assert.Equal(Guid.Parse(id), binding.EntityUid);
        Assert.Null(binding.ExternalId);
    }

    [Fact]
    public async Task Put_Does_Not_Create_A_Missing_User() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var id = Guid.NewGuid();

        using var response = await client.PutAsync($"{Users}/{id}", UserContent("Missing"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>().CountAsync(q => q));
    }

    [Fact]
    public async Task Cross_Domain_Writes_Cannot_Adopt_Or_Delete_A_Bound_User() {
        using var factory = new WebAppFactory();
        using var owner = CreateClient(factory, domain: "domain-a");
        using var other = CreateClient(factory, domain: "domain-b");
        var created = await CreateUserAsync(owner, "Owned-User", "Original", "owned-external");
        var id = created.GetProperty("id").GetString()!;

        using (var replaced = await other.PutAsync($"{Users}/{id}", UserContent("Adopted", externalId: "other-external"))) {
            Assert.Equal(HttpStatusCode.Forbidden, replaced.StatusCode);
        }
        using (var patched = await other.PatchAsync($"{Users}/{id}", PatchContent(Operation("replace", "displayName", "Changed")))) {
            Assert.Equal(HttpStatusCode.Forbidden, patched.StatusCode);
        }
        using (var deleted = await other.DeleteAsync($"{Users}/{id}")) {
            Assert.Equal(HttpStatusCode.Forbidden, deleted.StatusCode);
        }

        using (var scope = factory.Services.CreateScope()) {
            var stored = await scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>().FindByIdAsync(id);
            Assert.NotNull(stored);
            Assert.Equal("Owned-User", stored.UserName);
            Assert.Equal("Original", stored.DisplayName);
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(q => q));
        }

        using var ownerDelete = await owner.DeleteAsync($"{Users}/{id}");
        Assert.Equal(HttpStatusCode.NoContent, ownerDelete.StatusCode);
        using var verification = factory.Services.CreateScope();
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(q => q));
    }

    [Fact]
    public async Task Filters_By_UserName_And_ExternalId_Honor_Case_Rules() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory, domain: "domain-a");
        using var other = CreateClient(factory, domain: "domain-b");
        var alice = await CreateUserAsync(client, "Ａｌｉｃｅ", "Alice Example", "Ext-Alice");
        var aliceId = alice.GetProperty("id").GetString()!;
        await CreateUserAsync(client, "Bob", "Bob Example", "Ext-Bob");
        await CreateUserAsync(other, "Charlie", "Charlie Example", "Ext-Alice");

        using (var byUserName = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("userName eq \"ALICE\"")}")) {
            Assert.Equal(HttpStatusCode.OK, byUserName.StatusCode);
            var root = await ReadJsonAsync(byUserName);
            Assert.Equal(1, root.GetProperty("totalResults").GetInt32());
            Assert.Equal(aliceId, Assert.Single(root.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        }

        using (var byExternalIdExact = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("externalId eq \"Ext-Alice\"")}")) {
            Assert.Equal(HttpStatusCode.OK, byExternalIdExact.StatusCode);
            var root = await ReadJsonAsync(byExternalIdExact);
            Assert.Equal(1, root.GetProperty("totalResults").GetInt32());
            Assert.Equal(aliceId, Assert.Single(root.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        }

        using (var byExternalIdWrongCase = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("externalId eq \"ext-alice\"")}")) {
            Assert.Equal(HttpStatusCode.OK, byExternalIdWrongCase.StatusCode);
            Assert.Equal(0, (await ReadJsonAsync(byExternalIdWrongCase)).GetProperty("totalResults").GetInt32());
        }

        using (var compound = await client.GetAsync($"{Users}?filter={Uri.EscapeDataString("userName eq \"alice\" and externalId eq \"Ext-Alice\"")}")) {
            Assert.Equal(HttpStatusCode.OK, compound.StatusCode);
            var root = await ReadJsonAsync(compound);
            Assert.Equal(1, root.GetProperty("totalResults").GetInt32());
            Assert.Equal(aliceId, Assert.Single(root.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task Replace_And_Patch_Synchronize_And_Clear_ExternalId_With_Conflict_Checks() {
        using var factory = new WebAppFactory();
        using var client = CreateClient(factory);
        var first = await CreateUserAsync(client, "First-User", externalId: "ext-first");
        var second = await CreateUserAsync(client, "Second-User", externalId: "ext-second");
        var firstId = first.GetProperty("id").GetString()!;
        var secondId = second.GetProperty("id").GetString()!;

        using (var conflict = await client.PutAsync($"{Users}/{firstId}", UserContent("First-User", externalId: "ext-second"))) {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            AssertScimError(await ReadJsonAsync(conflict), "409", ScimConstants.Uniqueness);
        }

        using (var changed = await client.PutAsync($"{Users}/{firstId}", UserContent("First-User", externalId: "ext-updated"))) {
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.Equal("ext-updated", (await ReadJsonAsync(changed)).GetProperty("externalId").GetString());
        }

        using (var cleared = await client.PatchAsync($"{Users}/{firstId}", PatchContent(
            new Dictionary<string, object?> { ["op"] = "remove", ["path"] = "externalId" }))) {
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.False((await ReadJsonAsync(cleared)).TryGetProperty("externalId", out _));
        }

        using (var reused = await client.PutAsync($"{Users}/{secondId}", UserContent("Second-User", externalId: "ext-updated"))) {
            Assert.Equal(HttpStatusCode.OK, reused.StatusCode);
            Assert.Equal("ext-updated", (await ReadJsonAsync(reused)).GetProperty("externalId").GetString());
        }
    }

    [Fact]
    public async Task Users_Without_ExternalId_And_Cleared_ExternalId_Remain_Domain_Isolated_And_In_Groups() {
        using var factory = new WebAppFactory();
        using var owner = CreateClient(factory, domain: "domain-a");
        using var other = CreateClient(factory, domain: "domain-b");
        Guid nativeUid;
        using (var scope = factory.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var native = new SchemataUser { UserName = "Native-Unbound", DisplayName = "Native Unbound" };
            Assert.True((await manager.CreateAsync(native)).Succeeded);
            nativeUid = native.Uid;
        }

        var noExternal = await CreateUserAsync(owner, "No-External-User", "No External");
        var noExternalId = noExternal.GetProperty("id").GetString()!;
        var withExternal = await CreateUserAsync(owner, "Cleared-External-User", "Cleared External", "ext-member");
        var withExternalId = withExternal.GetProperty("id").GetString()!;

        using var groupResponse = await owner.PostAsync("/scim/v2/Groups", JsonContent(new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.GroupSchema },
            ["displayName"] = "Domain A Group",
            ["members"] = new[] {
                new Dictionary<string, object?> { ["value"] = noExternalId, ["type"] = "User" },
                new Dictionary<string, object?> { ["value"] = withExternalId, ["type"] = "User" },
            },
        }));
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var groupId = (await ReadJsonAsync(groupResponse)).GetProperty("id").GetString()!;

        using (var patchClear = await owner.PatchAsync($"{Users}/{withExternalId}", PatchContent(
            new Dictionary<string, object?> { ["op"] = "remove", ["path"] = "externalId" }))) {
            Assert.Equal(HttpStatusCode.OK, patchClear.StatusCode);
            Assert.False((await ReadJsonAsync(patchClear)).TryGetProperty("externalId", out _));
        }
        using (var putClear = await owner.PutAsync($"{Users}/{withExternalId}", UserContent("Cleared-External-User", "Updated Display"))) {
            Assert.Equal(HttpStatusCode.OK, putClear.StatusCode);
            Assert.False((await ReadJsonAsync(putClear)).TryGetProperty("externalId", out _));
        }

        foreach (var hiddenId in new[] { nativeUid.ToString(), noExternalId, withExternalId }) {
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{Users}/{hiddenId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsync($"{Users}/{hiddenId}", UserContent("Hijacked"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PatchAsync($"{Users}/{hiddenId}", PatchContent(Operation("replace", "displayName", "Hijacked")))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync($"{Users}/{hiddenId}")).StatusCode);
        }

        using (var otherList = await other.GetAsync(Users)) {
            Assert.Equal(0, (await ReadJsonAsync(otherList)).GetProperty("totalResults").GetInt32());
        }

        using (var groupPatch = await owner.PatchAsync($"/scim/v2/Groups/{groupId}", PatchContent(
            Operation("replace", "displayName", "Domain A Group Updated")))) {
            Assert.Equal(HttpStatusCode.OK, groupPatch.StatusCode);
            var members = (await ReadJsonAsync(groupPatch)).GetProperty("members").EnumerateArray()
                .Select(member => member.GetProperty("value").GetString()).OrderBy(value => value).ToArray();
            Assert.Equal(new[] { noExternalId, withExternalId }.OrderBy(value => value).ToArray(), members);
        }

        using var memberRead = await owner.GetAsync($"{Users}/{withExternalId}");
        Assert.Equal(groupId, Assert.Single((await ReadJsonAsync(memberRead)).GetProperty("groups").EnumerateArray())
            .GetProperty("value").GetString());
    }

    [Fact]
    public async Task Cross_Domain_Update_Returns_403_Before_409_External_Id_Conflict() {
        using var factory = new WebAppFactory();
        using var domainA = CreateClient(factory, domain: "domain-a");
        using var domainB = CreateClient(factory, domain: "domain-b");
        _ = await CreateUserAsync(domainA, "Domain-A-User", externalId: "taken-ext");
        var victim = await CreateUserAsync(domainB, "Domain-B-User", externalId: "victim-ext");
        var victimId = victim.GetProperty("id").GetString()!;

        using var put = await domainA.PutAsync($"{Users}/{victimId}", UserContent("Hijacked", externalId: "taken-ext"));
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);

        using var patch = await domainA.PatchAsync($"{Users}/{victimId}",
            PatchContent(Operation("replace", "externalId", "taken-ext")));
        Assert.Equal(HttpStatusCode.Forbidden, patch.StatusCode);
    }

    private static HttpClient CreateClient(WebAppFactory factory, bool authenticated = true, string domain = "domain-a") {

        var client = factory.CreateClient();
        if (authenticated) {
            client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
            client.DefaultRequestHeaders.Add("X-Test-Domain", domain);
        }

        return client;
    }

    private static async Task<JsonElement> CreateUserAsync(
        HttpClient client,
        string userName,
        string? displayName = null,
        string? externalId = null,
        bool? active = null) {
        using var response = await client.PostAsync(Users, UserContent(userName, displayName, active, externalId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static StringContent UserContent(
        string userName,
        string? displayName = null,
        bool? active = null,
        string? externalId = null,
        string? id = null,
        object? groups = null,
        object? meta = null) {
        var payload = new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.UserSchema },
            ["userName"] = userName,
        };
        if (displayName is not null) payload["displayName"] = displayName;
        if (active is not null) payload["active"] = active;
        if (externalId is not null) payload["externalId"] = externalId;
        if (id is not null) payload["id"] = id;
        if (groups is not null) payload["groups"] = groups;
        if (meta is not null) payload["meta"] = meta;
        return JsonContent(payload);
    }

    private static Dictionary<string, object?> Operation(string op, string path, object value) {
        return new() { ["op"] = op, ["path"] = path, ["value"] = value };
    }

    private static StringContent PatchContent(params object[] operations) {
        return JsonContent(new Dictionary<string, object?> {
            ["schemas"] = new[] { ScimConstants.PatchOpSchema },
            ["Operations"] = operations,
        });
    }

    private static StringContent JsonContent(object payload) {
        return new(JsonSerializer.Serialize(payload), Encoding.UTF8, ScimConstants.MediaType);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static void AssertScimError(JsonElement root, string status, string? scimType = null) {
        Assert.Equal(ScimConstants.ErrorSchema, root.GetProperty("schemas")[0].GetString());
        Assert.Equal(status, root.GetProperty("status").GetString());
        if (scimType is null) {
            Assert.False(root.TryGetProperty("scimType", out _));
        } else {
            Assert.Equal(scimType, root.GetProperty("scimType").GetString());
        }
        Assert.False(root.TryGetProperty("error", out _));
    }
}
