using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimProviderLifecycleShould
{
    private const string Applications = "/scim/v2/Applications";
    private const string ApplicationSchema = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/Application";
    private const string AuthorizationSchema = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/ApplicationAuthorization";

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Derived_Applications_Share_Manager_Metadata_And_Permissions(string provider) {
        using var host = new ProviderHost($"Provider{provider}");
        using var client = Client(host);
        using var other = Client(host, "domain-b");

        using (var schema = await client.GetAsync("/scim/v2/Schemas")) {
            var resources = (await JsonAsync(schema)).GetProperty("Resources").EnumerateArray();
            var application = resources.Single(resource => resource.GetProperty("id").GetString() == ApplicationSchema);
            var attributes = application.GetProperty("attributes").EnumerateArray()
                .ToDictionary(attribute => attribute.GetProperty("name").GetString()!);
            Assert.Equal("string", attributes["clientName"].GetProperty("type").GetString());
            Assert.Equal("complex", attributes["jwks"].GetProperty("type").GetString());
            Assert.True(attributes["jwks"].GetProperty("multiValued").GetBoolean());
            Assert.False(attributes.ContainsKey("clientSecret"));
            Assert.False(attributes.ContainsKey("registrationAccessToken"));
        }

        var body = ValidBody("Provider Application", "shared-application");
        body[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Token" } };
        var created = await SendAsync(client, HttpMethod.Post, Applications, body, privileged: true);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var root = created.Json();
        var id = root.GetProperty("id").GetString()!;
        var clientId = root.GetProperty("clientId").GetString()!;
        Assert.NotEqual(id, clientId);
        Assert.Equal("shared-application", root.GetProperty("externalId").GetString());
        AssertRedacted(root);

        var foreignBody = ValidBody("Foreign Application", "shared-application");
        var foreign = await SendAsync(other, HttpMethod.Post, Applications, foreignBody);
        Assert.Equal(HttpStatusCode.Created, foreign.Status);
        Assert.NotEqual(id, foreign.Json().GetProperty("id").GetString());
        var second = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Second Application", "second-application"));
        Assert.Equal(HttpStatusCode.Created, second.Status);

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var stored = await manager.FindByClientIdAsync(clientId);
            Assert.NotNull(stored);
            Assert.IsType<ProviderApplication>(stored);
            Assert.False(string.IsNullOrWhiteSpace(stored.Name));
            Assert.True(await manager.HasPermissionAsync(stored, "e:/Connect/Token"));
            await manager.SetClientNameAsync(stored, "Native manager");
            await manager.UpdateAsync(stored);
        }
        var nativeRead = await SendAsync(client, HttpMethod.Get, $"{Applications}/{id}");
        Assert.Equal("Native manager", nativeRead.Json().GetProperty("clientName").GetString());

        var page = await SendAsync(client, HttpMethod.Get, $"{Applications}?startIndex=2&count=1");
        Assert.Equal(2, page.Json().GetProperty("totalResults").GetInt32());
        Assert.Equal(1, page.Json().GetProperty("itemsPerPage").GetInt32());
        Assert.Single(page.Json().GetProperty("Resources").EnumerateArray());
        var otherPage = await SendAsync(other, HttpMethod.Get, Applications);
        Assert.Equal(1, otherPage.Json().GetProperty("totalResults").GetInt32());
        Assert.Single(otherPage.Json().GetProperty("Resources").EnumerateArray());
        var filter = Uri.EscapeDataString("CLIENTNAME eq \"Native manager\"");
        var filtered = await SendAsync(client, HttpMethod.Get, $"{Applications}?filter={filter}&attributes=clientName");
        var projected = Assert.Single(filtered.Json().GetProperty("Resources").EnumerateArray());
        Assert.Equal("Native manager", projected.GetProperty("clientName").GetString());
        Assert.False(projected.TryGetProperty("grantTypes", out _));

        var deniedBody = ValidBody("Denied policy", "shared-application");
        deniedBody[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Introspect" } };
        var denied = await SendAsync(client, HttpMethod.Put, $"{Applications}/{id}", deniedBody);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("Native manager", (await SendAsync(client, HttpMethod.Get, $"{Applications}/{id}")).Json()
            .GetProperty("clientName").GetString());

        var patched = await SendAsync(client, HttpMethod.Patch, $"{Applications}/{id}", new {
            schemas = new[] { ScimConstants.PatchOpSchema },
            Operations = new object[] {
                new { op = "replace", path = "clientName", value = "SCIM patched" },
                new { op = "replace", path = "externalId", value = "after-application" },
            },
        });
        Assert.Equal(HttpStatusCode.OK, patched.Status);
        Assert.Equal(id, patched.Json().GetProperty("id").GetString());
        Assert.Equal(clientId, patched.Json().GetProperty("clientId").GetString());
        AssertRedacted(patched.Json());
        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var stored = await manager.FindByClientIdAsync(clientId);
            Assert.NotNull(stored);
            Assert.Equal("SCIM patched", stored.ClientName);
            Assert.True(await manager.HasPermissionAsync(stored, "e:/Connect/Token"));
        }

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var stored = await manager.FindByClientIdAsync(clientId);
            Assert.NotNull(stored);
            await manager.DeleteAsync(stored);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Delete,
            $"{Applications}/{second.Json().GetProperty("id").GetString()}")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(other, HttpMethod.Delete,
            $"{Applications}/{foreign.Json().GetProperty("id").GetString()}")).Status);
        using var verification = host.Services.CreateScope();
        Assert.Null(await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>()
            .FindByClientIdAsync(clientId));
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(query => query));
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>().CountAsync(query => query));
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Dcr_Manager_And_Scim_Share_One_OAuth_Client(string provider) {
        using var host = new ProviderHost($"Provider{provider}");
        using var client = Client(host);
        var registration = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/callback" },
            ["client_name"] = "DCR Application",
            ["scope"] = "openid api",
        });
        Assert.Equal(HttpStatusCode.Created, registration.Status);
        var registered = registration.Json();
        var clientId = registered.GetProperty("client_id").GetString()!;
        var clientSecret = registered.GetProperty("client_secret").GetString()!;
        var registrationToken = registered.GetProperty("registration_access_token").GetString()!;

        Guid uid;
        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var stored = await manager.FindByClientIdAsync(clientId);
            Assert.NotNull(stored);
            Assert.IsType<ProviderApplication>(stored);
            uid = stored.Uid;
            await manager.SetClientNameAsync(stored, "Manager renamed");
            await manager.UpdateAsync(stored);
        }
        var managerDcr = await RequestRegistrationAsync(client, HttpMethod.Get, clientId, registrationToken);
        Assert.Equal(HttpStatusCode.OK, managerDcr.Status);
        Assert.Equal("Manager renamed", managerDcr.Json().GetProperty("client_name").GetString());
        var managerScim = await SendAsync(client, HttpMethod.Get, $"{Applications}/{uid}");
        Assert.Equal("Manager renamed", managerScim.Json().GetProperty("clientName").GetString());
        Assert.False(managerScim.Json().TryGetProperty("registrationAccessToken", out _));

        var replacement = new Dictionary<string, object?> {
            ["schemas"] = new[] { ApplicationSchema },
            ["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretPost,
            ["redirectUris"] = new[] { "https://localhost/callback" },
            ["grantTypes"] = new[] { GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode },
            ["responseTypes"] = new[] { ResponseTypes.Code },
            ["clientName"] = "SCIM renamed",
            ["externalId"] = "dcr-external",
            ["scope"] = "openid api",
            [AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Token" } },
        };
        var replaced = await SendAsync(client, HttpMethod.Put, $"{Applications}/{uid}", replacement, privileged: true);
        Assert.Equal(HttpStatusCode.OK, replaced.Status);
        var scimDcr = await RequestRegistrationAsync(client, HttpMethod.Get, clientId, registrationToken);
        Assert.Equal(HttpStatusCode.OK, scimDcr.Status);
        Assert.Equal("SCIM renamed", scimDcr.Json().GetProperty("client_name").GetString());
        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var stored = await manager.FindByClientIdAsync(clientId);
            Assert.NotNull(stored);
            Assert.True(await manager.HasPermissionAsync(stored, "e:/Connect/Token"));
        }

        using var token = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = GrantTypes.ClientCredentials,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        using var tokenJson = JsonDocument.Parse(await token.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(tokenJson.RootElement.GetProperty("access_token").GetString()));

        var otherRegistration = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.None,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/other-callback" },
            ["client_name"] = "Other DCR Application",
        });
        Assert.Equal(HttpStatusCode.Created, otherRegistration.Status);
        var otherId = otherRegistration.Json().GetProperty("client_id").GetString()!;
        var otherToken = otherRegistration.Json().GetProperty("registration_access_token").GetString()!;

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete }) {
            var forbidden = await RequestRegistrationAsync(client, method, clientId, otherToken);
            Assert.Equal(HttpStatusCode.Unauthorized, forbidden.Status);
            var challenge = Assert.Single(forbidden.Challenges);
            Assert.Equal("Bearer", challenge.Scheme);
            Assert.Equal("error=\"invalid_token\"", challenge.Parameter);
        }

        var stillOwned = await RequestRegistrationAsync(client, HttpMethod.Get, clientId, registrationToken);
        Assert.Equal(HttpStatusCode.OK, stillOwned.Status);
        Assert.Equal("SCIM renamed", stillOwned.Json().GetProperty("client_name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await RequestRegistrationAsync(client, HttpMethod.Delete, otherId, otherToken)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Delete, $"{Applications}/{uid}")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await RequestRegistrationAsync(client, HttpMethod.Get, clientId, registrationToken)).Status);
        using var verification = host.Services.CreateScope();
        Assert.Null(await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>()
            .FindByClientIdAsync(clientId));
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().CountAsync(query => query));
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>().CountAsync(query => query));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scim_Deactivation_Blocks_Exchange_Of_An_Unused_Authorization_Code(bool delete) {
        const string redirectUri = "https://localhost/callback";
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        using var host = new ProviderHost("Combined");
        using var scim = Client(host);
        using var oauth = Client(host);

        var user = await SendAsync(scim, HttpMethod.Post, "/scim/v2/Users", new {
            schemas = new[] { ScimConstants.UserSchema }, userName = "deactivation", active = true,
        });
        Assert.Equal(HttpStatusCode.Created, user.Status);
        var userId = user.Json().GetProperty("id").GetString()!;
        string subject;
        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(userId);
            Assert.NotNull(stored);
            Assert.True(stored.AdministrativelyActive);
            subject = Assert.IsType<string>(stored.CanonicalName);
        }
        oauth.DefaultRequestHeaders.Add("X-Test-Subject", subject);

        var body = ValidBody("Deactivation client", "deactivation-client");
        body[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Authorize", "e:/Connect/Token" } };
        var created = await SendAsync(scim, HttpMethod.Post, Applications, body, privileged: true);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var clientId = created.Json().GetProperty("clientId").GetString()!;

        async Task<string> AuthorizeAsync(string state) {
            using var authorize = await oauth.GetAsync($"/connect/authorize?client_id={Uri.EscapeDataString(clientId)}"
                + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&scope=openid&prompt=consent&state={state}"
                + $"&code_challenge={challenge}&code_challenge_method=S256");
            Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
            var location = Assert.IsAssignableFrom<Uri>(authorize.Headers.Location);
            Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));
            var interaction = HttpUtility.ParseQueryString(location.Query);
            using var approve = await oauth.PostAsync("/connect/interact", new FormUrlEncodedContent(new Dictionary<string, string> {
                ["code"] = Assert.IsType<string>(interaction["code"]),
                ["code_type"] = Assert.IsType<string>(interaction["code_type"]),
            }));
            Assert.Equal(HttpStatusCode.Found, approve.StatusCode);
            var callback = Assert.IsAssignableFrom<Uri>(approve.Headers.Location);
            Assert.Equal(redirectUri, callback.GetLeftPart(UriPartial.Path));
            var query = HttpUtility.ParseQueryString(callback.Query);
            Assert.Equal(state, query["state"]);
            Assert.Null(query["error"]);
            return Assert.IsType<string>(query["code"]);
        }

        Task<HttpResponseMessage> ExchangeAsync(string code) => oauth.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string> {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
                ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier,
            }));

        var acceptedCode = await AuthorizeAsync("active-control");
        var unusedCode = await AuthorizeAsync("deactivation");
        Assert.NotEqual(acceptedCode, unusedCode);

        using (var issued = await ExchangeAsync(acceptedCode)) {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await JsonAsync(issued)).GetProperty("access_token").GetString()));
        }
        Assert.Equal(1, await CountAccessTokensAsync());

        var userUri = $"/scim/v2/Users/{userId}";
        if (delete) {
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(scim, HttpMethod.Delete, userUri)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(scim, HttpMethod.Get, userUri)).Status);
        } else {
            var deactivated = await SendAsync(scim, HttpMethod.Patch, userUri, new {
                schemas = new[] { ScimConstants.PatchOpSchema },
                Operations = new[] { new { op = "replace", path = "active", value = false } },
            });
            Assert.Equal(HttpStatusCode.OK, deactivated.Status);
            Assert.False(deactivated.Json().GetProperty("active").GetBoolean());
        }

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(userId);
            if (delete) {
                Assert.Null(stored);
            } else {
                Assert.NotNull(stored);
                Assert.False(stored.AdministrativelyActive);
            }
        }

        var before = await CountAccessTokensAsync();
        using var denied = await ExchangeAsync(unusedCode);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var error = await JsonAsync(denied);
        Assert.Equal("invalid_grant", error.GetProperty("error").GetString());
        Assert.False(error.TryGetProperty("access_token", out _));
        Assert.False(error.TryGetProperty("refresh_token", out _));
        Assert.False(error.TryGetProperty("id_token", out _));
        Assert.Equal(before, await CountAccessTokensAsync());

        async Task<int> CountAccessTokensAsync() {
            using var scope = host.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
                .CountAsync(query => query.Where(token => token.Parent == subject && token.Type == TokenTypes.AccessToken));
        }
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Failed_Application_Write_Preserves_Manager_And_Scim_Views(string provider) {
        using var host = new ProviderHost($"Provider{provider}");
        using var client = Client(host);
        var created = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Before failure", "before-external"));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Json().GetProperty("id").GetString()!;
        var clientId = created.Json().GetProperty("clientId").GetString()!;

        var failed = await SendAsync(client, HttpMethod.Patch, $"{Applications}/{id}", new {
            schemas = new[] { ScimConstants.PatchOpSchema },
            Operations = new object[] {
                new { op = "replace", path = "clientName", value = "After failure" },
                new { op = "replace", path = "externalId", value = "fail-binding" },
            },
        });
        Assert.True(failed.Status == HttpStatusCode.InternalServerError, failed.Body);

        var scim = await SendAsync(client, HttpMethod.Get, $"{Applications}/{id}");
        Assert.Equal("Before failure", scim.Json().GetProperty("clientName").GetString());
        Assert.Equal("before-external", scim.Json().GetProperty("externalId").GetString());
        using var verification = host.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>()
            .FindByClientIdAsync(clientId);
        Assert.NotNull(stored);
        Assert.Equal("Before failure", stored.ClientName);
        var binding = await verification.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>()
            .SingleOrDefaultAsync(query => query.Where(row => row.EntityUid == stored.Uid));
        Assert.NotNull(binding);
        Assert.Equal("before-external", binding.ExternalId);
    }

    [Fact]
    public async Task Primary_Application_Veto_Preserves_The_Provisioned_Client_And_Binding() {
        using var host = new ProviderHost("ProviderEfCoreVeto");
        using var client = Client(host);
        var rejectedCreate = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Vetoed", "rejected-key"));
        Assert.Equal(HttpStatusCode.Conflict, rejectedCreate.Status);

        var created = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Original", "original-key"));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Json().GetProperty("id").GetString()!;
        var clientId = created.Json().GetProperty("clientId").GetString()!;
        var rejectedUpdate = await SendAsync(client, HttpMethod.Put, $"{Applications}/{id}", ValidBody("Vetoed", "changed-key"));
        Assert.Equal(HttpStatusCode.Conflict, rejectedUpdate.Status);
        host.Services.GetRequiredService<ApplicationMutationVeto>().Delete = true;
        var rejectedDelete = await SendAsync(client, HttpMethod.Delete, $"{Applications}/{id}");
        Assert.Equal(HttpStatusCode.Conflict, rejectedDelete.Status);

        using var verification = host.Services.CreateScope();
        var services = verification.ServiceProvider;
        Assert.Equal(1, await services.GetRequiredService<IRepository<ProviderApplication>>().CountAsync(q => q));
        Assert.Equal("Original", (await services.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId))?.ClientName);
        Assert.Equal("original-key", (await services.GetRequiredService<IRepository<ScimProvisioningBinding>>()
            .SingleOrDefaultAsync(q => q))?.ExternalId);
    }

    [Fact]
    public async Task Registration_Veto_Rolls_Back_Replacement_And_Post_Commit_Failure_Does_Not_Claim_Rejection() {
        using var host = new ProviderHost("ProviderEfCoreRegistrationVeto");
        using var client = Client(host);
        var registered = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/callback" },
            ["client_name"] = "Original",
            ["jwks_uri"] = "https://localhost/jwks-original",
        });
        Assert.Equal(HttpStatusCode.Created, registered.Status);
        var clientId = registered.Json().GetProperty("client_id").GetString()!;
        var rat = registered.Json().GetProperty("registration_access_token").GetString()!;

        Guid uid;
        string? parent;
        string? originalCredential;
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var application = await services.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId);
            Assert.NotNull(application);
            uid = application.Uid;
            parent = application.CanonicalName;
            Assert.NotNull(parent);
            var secret = await services.GetRequiredService<IRepository<SchemataSecurity>>().SingleOrDefaultAsync(q =>
                q.Where(row => row.Parent == parent && row.Kind == SecurityConstants.Kinds.Password));
            Assert.NotNull(secret);
            Assert.Equal(SecurityConstants.Statuses.Valid, secret.Status);
            originalCredential = secret.Value;
        }
        var binding = ValidBody("Original", "original-key");
        binding["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretPost;
        binding["jwksUri"] = "https://localhost/jwks-original";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"{Applications}/{uid}", binding, privileged: true)).Status);

        async Task<Response> ReplaceAsync(string label) {
            using var message = new HttpRequestMessage(HttpMethod.Put, $"/connect/register/{clientId}") {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    client_id = clientId, client_name = label, token_endpoint_auth_method = ClientAuthMethods.None,
                    redirect_uris = new[] { "https://localhost/callback" }, grant_types = new[] { GrantTypes.AuthorizationCode },
                    response_types = new[] { ResponseTypes.Code }, jwks_uri = "https://localhost/jwks-replaced",
                }), Encoding.UTF8, "application/json"),
            };
            message.Headers.Authorization = new("Bearer", rat);
            using var response = await client.SendAsync(message);
            return new(response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var rejected = await ReplaceAsync("Vetoed");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        Assert.Equal("invalid_client_metadata", rejected.Json().GetProperty("error").GetString());
        var scim = await SendAsync(client, HttpMethod.Get, $"{Applications}/{uid}");
        Assert.Equal("Original", scim.Json().GetProperty("clientName").GetString());
        Assert.Equal("https://localhost/jwks-original", scim.Json().GetProperty("jwksUri").GetString());
        Assert.Equal("original-key", scim.Json().GetProperty("externalId").GetString());
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var secret = await services.GetRequiredService<IRepository<SchemataSecurity>>().SingleOrDefaultAsync(q =>
                q.Where(row => row.Parent == parent && row.Kind == SecurityConstants.Kinds.Password));
            Assert.NotNull(secret);
            Assert.Equal(originalCredential, secret.Value);
            Assert.Equal(SecurityConstants.Statuses.Valid, secret.Status);
            var current = await services.GetRequiredService<IRepository<SchemataToken>>()
                .SingleOrDefaultAsync(q => q.Where(token => token.ReferenceId == rat));
            Assert.Equal(TokenStatuses.Valid, current?.Status);
        }

        var failed = await ReplaceAsync("Confirmed commit");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        using var verification = host.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId);
        Assert.Equal("Confirmed commit", stored?.ClientName);
        Assert.Equal(ClientAuthMethods.None, stored?.TokenEndpointAuthMethod);
        var predecessor = await verification.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
            .SingleOrDefaultAsync(q => q.Where(token => token.ReferenceId == rat));
        Assert.Equal(TokenStatuses.Redeemed, predecessor?.Status);
    }

    [Fact]
    public async Task Scim_Registration_Advisor_Rejects_Changes_Before_Commit() {
        using var host = new ProviderHost("ProviderEfCoreRegistrationVeto");
        using var client = Client(host);
        var create = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Vetoed", "reusable"));
        Assert.Equal(HttpStatusCode.BadRequest, create.Status);

        var created = await SendAsync(client, HttpMethod.Post, Applications, ValidBody("Original", "reusable"));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Json().GetProperty("id").GetString();
        var rejected = await SendAsync(client, HttpMethod.Put, $"{Applications}/{id}", ValidBody("Vetoed", "not-applied"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        var resource = await SendAsync(client, HttpMethod.Get, $"{Applications}/{id}");
        Assert.Equal("Original", resource.Json().GetProperty("clientName").GetString());
        Assert.Equal("reusable", resource.Json().GetProperty("externalId").GetString());

        var failedAfterCommit = await SendAsync(client, HttpMethod.Put, $"{Applications}/{id}", ValidBody("Confirmed commit", "applied"));
        Assert.Equal(HttpStatusCode.InternalServerError, failedAfterCommit.Status);
        var committed = await SendAsync(client, HttpMethod.Get, $"{Applications}/{id}");
        Assert.Equal("Confirmed commit", committed.Json().GetProperty("clientName").GetString());
        Assert.Equal("applied", committed.Json().GetProperty("externalId").GetString());
    }

    private static Dictionary<string, object?> ValidBody(string name, string externalId) {
        return new() {
            ["schemas"] = new[] { ApplicationSchema },
            ["tokenEndpointAuthMethod"] = ClientAuthMethods.None,
            ["redirectUris"] = new[] { "https://localhost/callback" },
            ["grantTypes"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.RefreshToken },
            ["responseTypes"] = new[] { ResponseTypes.Code },
            ["clientName"] = name,
            ["externalId"] = externalId,
            ["scope"] = "openid offline_access",
        };
    }

    private static HttpClient Client(ProviderHost host, string domain = "domain-a") {
        var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
        client.DefaultRequestHeaders.Add("X-Test-Domain", domain);
        return client;
    }

    private static async Task<Response> SendAsync(
        HttpClient client,
        HttpMethod method,
        string uri,
        object? body = null,
        bool privileged = false
    ) {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, ScimConstants.MediaType);
        if (privileged) request.Headers.Add("X-Test-Permissions", "allow");
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<Response> RegisterAsync(HttpClient client, Dictionary<string, object?> body) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/register") {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", "initial-token");
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<Response> RequestRegistrationAsync(HttpClient client, HttpMethod method, string clientId, string token) {
        using var request = new HttpRequestMessage(method, $"/connect/register/{clientId}");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync()) {
            Challenges = response.Headers.WwwAuthenticate.ToArray(),
        };
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static void AssertRedacted(JsonElement root) {
        foreach (var field in new[] { "clientSecret", "clientSecretExpiresAt", "registrationAccessToken", "registrationClientUri", "accessToken", "refreshToken", "password" }) {
            Assert.False(root.TryGetProperty(field, out _));
        }
    }

    private sealed record Response(HttpStatusCode Status, string Body)
    {
        public AuthenticationHeaderValue[] Challenges { get; init; } = [];

        public JsonElement Json() {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }
    }

    private sealed class ProviderHost(string environment) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment(environment);
            builder.UseContentRoot(Path.GetDirectoryName(typeof(ProviderHost).Assembly.Location)!);
        }
    }
}
