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
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Scim.Services;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.Repository;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Scim.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Tests.AuthorizationScim;
using Xunit;
using ProviderHost = Schemata.Tests.AuthorizationScim.AuthorizationScimHost<Schemata.Authorization.Scim.Integration.Tests.Program>;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using static Schemata.Tests.AuthorizationScim.ScimRequests;

namespace Schemata.Authorization.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimProviderLifecycleShould
{
    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task One_Scope_Can_Commit_Application_Bindings_After_A_Rolled_Back_Write(string provider) {
        using var host = new ProviderHost($"Provider{provider}ScopedWrites");
        using var client = Client(host);
        await using var scope = host.Services.CreateAsyncScope();
        var handler = Assert.Single(scope.ServiceProvider.GetServices<IScimResourceHandler>(), value => value.ResourceType.Name == "Application");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scim_domain", "domain-a")]));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.CreateAsync((JsonObject)JsonSerializer.SerializeToNode(ValidBody("Rolled back", "fail-binding"))!, principal, default));
        Assert.Equal("The binding write failed.", error.Message);

        var first = await handler.CreateAsync((JsonObject)JsonSerializer.SerializeToNode(ValidBody("First confirmed", "first"))!, principal, default);
        var second = await handler.CreateAsync((JsonObject)JsonSerializer.SerializeToNode(ValidBody("Second confirmed", "second"))!, principal, default);
        Assert.NotEqual(first.Id, second.Id);

        var firstResult = await SendAsync(client, HttpMethod.Get, $"{Applications}/{first.Id}");
        var secondResult = await SendAsync(client, HttpMethod.Get, $"{Applications}/{second.Id}");
        Assert.Equal(HttpStatusCode.OK, firstResult.Status);
        Assert.Equal(HttpStatusCode.OK, secondResult.Status);
        Assert.Equal("first", firstResult.Json().GetProperty("externalId").GetString());
        Assert.Equal("second", secondResult.Json().GetProperty("externalId").GetString());
        Assert.Equal("Second confirmed", secondResult.Json().GetProperty("clientName").GetString());

        var listed = await SendAsync(client, HttpMethod.Get, Applications);
        Assert.Equal(HttpStatusCode.OK, listed.Status);
        Assert.Equal(2, listed.Json().GetProperty("totalResults").GetInt32());

        var originalSearch = await handler.SearchAsync(new(), principal, default);
        var originalMatch = Assert.IsType<ScimApplicationResource>(Assert.Single(originalSearch.Resources, resource => resource.Id == first.Id));
        Assert.Equal("First confirmed", originalMatch.Attributes["clientName"].GetString());

        var original = Assert.IsType<ScimApplicationResource>(await handler.GetAsync(first.Id!, principal, default));
        Assert.Equal("First confirmed", original.Attributes["clientName"].GetString());
        Assert.Equal("first", original.ExternalId);
        await handler.ReplaceAsync(first.Id!,
            (JsonObject)JsonSerializer.SerializeToNode(ValidBody("First updated", "first-updated"))!, principal, default);
        var reloaded = Assert.IsType<ScimApplicationResource>(await handler.GetAsync(first.Id!, principal, default));
        Assert.Equal("First updated", reloaded.Attributes["clientName"].GetString());
        Assert.Equal("first-updated", reloaded.ExternalId);
        Assert.Equal("First confirmed", reloaded.Attributes["softwareVersion"].GetString());
        Assert.Equal("second", (await handler.GetAsync(second.Id!, principal, default))?.ExternalId);

        var search = await handler.SearchAsync(new(), principal, default);
        var match = Assert.IsType<ScimApplicationResource>(Assert.Single(search.Resources, resource => resource.Id == first.Id));
        Assert.Equal("First updated", match.Attributes["clientName"].GetString());
        Assert.Equal("first-updated", match.ExternalId);
        Assert.Equal("First confirmed", match.Attributes["softwareVersion"].GetString());
    }

    [Fact]
    public async Task Repeated_Application_Misses_And_Empty_Searches_Work_With_One_Read_Connection() {
        using var host = new ProviderHost("ProviderLinqToDbLimitedReads");
        await using var scope = host.Services.CreateAsyncScope();
        var handler = Assert.Single(scope.ServiceProvider.GetServices<IScimResourceHandler>(), value => value.ResourceType.Name == "Application");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scim_domain", "domain-a")]));

        Assert.Null(await handler.GetAsync("00000000-0000-0000-0000-000000000001", principal, default));
        Assert.Null(await handler.GetAsync("00000000-0000-0000-0000-000000000002", principal, default));
        var first = await handler.SearchAsync(new(), principal, default);
        var second = await handler.SearchAsync(new(), principal, default);
        Assert.Equal(0, first.TotalResults);
        Assert.Empty(first.Resources);
        Assert.Equal(0, second.TotalResults);
        Assert.Empty(second.Resources);
    }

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
    [InlineData("EfCore", false)]
    [InlineData("EfCore", true)]
    [InlineData("LinqToDb", false)]
    [InlineData("LinqToDb", true)]
    public async Task Both_Registration_Writes_Apply_The_Same_Metadata_And_Invalidate_The_Old_Secret(string provider, bool scim) {
        using var host = new ProviderHost($"Provider{provider}MetadataParity");
        using var client = Client(host);
        var registered = await RegisterAsync(client, new() {
            ["client_name"] = "Original",
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.ClientCredentials },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/callback" },
            ["scope"] = "openid api",
        });
        Assert.Equal(HttpStatusCode.Created, registered.Status);
        var clientId = registered.Json().GetProperty("client_id").GetString()!;
        var secret = registered.Json().GetProperty("client_secret").GetString()!;
        var rat = registered.Json().GetProperty("registration_access_token").GetString()!;
        var list = await SendAsync(client, HttpMethod.Get, Applications);
        var id = Assert.Single(list.Json().GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString();
        var uri = $"{Applications}/{id}";

        var initial = ValidBody("Original", "original-key");
        initial["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretPost;
        initial["grantTypes"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.ClientCredentials };
        initial["scope"] = "openid api";
        initial[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Token" } };
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, uri, initial, privileged: true)).Status);

        async Task AssertTokenExchangeAsync(bool accepted) {
            using var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = GrantTypes.ClientCredentials, ["client_id"] = clientId, ["client_secret"] = secret,
            }));
            var json = await JsonAsync(response);
            if (accepted) {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.False(string.IsNullOrEmpty(json.GetProperty("access_token").GetString()));
            } else {
                Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized, json.GetRawText());
                Assert.Equal(OAuthErrors.InvalidClient, json.GetProperty("error").GetString());
                Assert.False(json.TryGetProperty("access_token", out _));
            }
        }

        Task<Response> ReplaceAsync(string method, string externalId, string? responseAlgorithm = null) {
            if (scim) {
                var body = ValidBody("Updated", externalId);
                body["tokenEndpointAuthMethod"] = method;
                body["grantTypes"] = new[] { GrantTypes.AuthorizationCode };
                body["scope"] = "openid profile";
                if (responseAlgorithm is not null) body["idTokenSignedResponseAlg"] = responseAlgorithm;
                return SendAsync(client, HttpMethod.Put, uri, body);
            }

            return RequestRegistrationAsync(client, HttpMethod.Put, clientId, rat, new {
                client_id = clientId, client_name = "Updated", token_endpoint_auth_method = method,
                grant_types = new[] { GrantTypes.AuthorizationCode }, response_types = new[] { ResponseTypes.Code },
                redirect_uris = new[] { "https://localhost/callback" }, scope = "openid profile",
                id_token_signed_response_alg = responseAlgorithm,
            });
        }

        await AssertTokenExchangeAsync(true);

        foreach (var (method, algorithm) in new[] {
                     (ClientAuthMethods.ClientSecretPost, (string?)"ES512"),
                     (ClientAuthMethods.ClientSecretJwt, null),
                 }) {
            var rejected = await ReplaceAsync(method, "rejected-key", algorithm);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
            Assert.Equal(scim ? ScimConstants.InvalidValue : OAuthErrors.InvalidClientMetadata,
                rejected.Json().GetProperty(scim ? "scimType" : "error").GetString());
            var unchanged = (await SendAsync(client, HttpMethod.Get, uri)).Json();
            Assert.Equal("Original", unchanged.GetProperty("clientName").GetString());
            Assert.Equal("original-key", unchanged.GetProperty("externalId").GetString());
        }

        if (scim) {
            var failed = await ReplaceAsync(ClientAuthMethods.None, "fail-binding");
            Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
            var rolledBack = (await SendAsync(client, HttpMethod.Get, uri)).Json();
            Assert.Equal("Original", rolledBack.GetProperty("clientName").GetString());
            Assert.Equal("original-key", rolledBack.GetProperty("externalId").GetString());
            Assert.Equal(ClientAuthMethods.ClientSecretPost, rolledBack.GetProperty("tokenEndpointAuthMethod").GetString());
            await AssertTokenExchangeAsync(true);
        }

        var replaced = await ReplaceAsync(ClientAuthMethods.None, "updated-key");
        Assert.Equal(HttpStatusCode.OK, replaced.Status);
        var projection = await SendAsync(client, HttpMethod.Get, uri);
        Assert.Equal(HttpStatusCode.OK, projection.Status);
        var current = projection.Json();
        Assert.Equal("Updated", current.GetProperty("clientName").GetString());
        Assert.Equal(ClientAuthMethods.None, current.GetProperty("tokenEndpointAuthMethod").GetString());
        Assert.Equal("openid profile", current.GetProperty("scope").GetString());
        Assert.Equal(SigningAlgorithms.RsaSha256, current.GetProperty("idTokenSignedResponseAlg").GetString());
        Assert.Equal(scim ? "updated-key" : "original-key", current.GetProperty("externalId").GetString());
        AssertRedacted(current);
        Assert.DoesNotContain("registration_access_token", projection.Body);
        Assert.DoesNotContain(secret, projection.Body);

        await AssertTokenExchangeAsync(false);
        using var verification = host.Services.CreateScope();
        var application = await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>()
            .FindByClientIdAsync(clientId);
        Assert.NotNull(application);
        var parent = application.CanonicalName;
        var originalSecret = await verification.ServiceProvider.GetRequiredService<IRepository<SchemataSecurity>>()
            .SingleOrDefaultAsync(q => q.Where(row => row.Parent == parent && row.Kind == SecurityConstants.Kinds.Password));
        Assert.Equal(SecurityConstants.Statuses.Revoked, originalSecret?.Status);
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Scim_Treats_Omitted_Web_Auth_Method_As_Basic_When_Replacing_Credentials(string provider) {
        const string clientId = "managed-web-client";
        const string secret = "original-password";
        using var host = new ProviderHost($"Provider{provider}MetadataParity");
        using var client = Client(host);

        Guid uid;
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var manager = services.GetRequiredService<IApplicationManager<ProviderApplication>>();
            var application = await manager.CreateAsync(new ProviderApplication {
                ClientId = clientId,
                ClientName = "Manager-created client",
                ApplicationType = ApplicationTypes.Web,
                GrantTypes = [GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode],
                ResponseTypes = [ResponseTypes.Code],
                RedirectUris = ["https://localhost/callback"],
                Scope = "api",
                Permissions = ["e:/Connect/Token"],
            });
            Assert.NotNull(application);
            Assert.Null(application.TokenEndpointAuthMethod);
            uid = application.Uid;

            var row = new SchemataSecurity {
                Parent = SecurityParents.Application(application),
                Key = clientId,
                Kind = SecurityConstants.Kinds.Password,
                Usage = SecurityConstants.Usages.Authentication,
                Algorithm = SecurityConstants.Algorithms.Pbkdf2,
                Status = SecurityConstants.Statuses.Valid,
            };
            row.Value = await services.GetRequiredService<ISecretVerifier>().HashAsync(row, secret);
            await services.GetRequiredService<ISecurityStore<SchemataSecurity>>().CreateAsync(row);
        }

        async Task<Response> ExchangeAsync() {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["grant_type"] = GrantTypes.ClientCredentials,
                    ["scope"] = "api",
                }),
            };
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{secret}")));
            using var response = await client.SendAsync(request);
            return new(response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var uri = $"{Applications}/{uid}";
        var before = await ExchangeAsync();
        Assert.Equal(HttpStatusCode.OK, before.Status);
        Assert.False(string.IsNullOrEmpty(before.Json().GetProperty("access_token").GetString()));

        var body = ValidBody("Updated", "managed-binding");
        body["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretJwt;
        var rejected = await SendAsync(client, HttpMethod.Put, uri, body, privileged: true);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        Assert.Equal(ScimConstants.InvalidValue, rejected.Json().GetProperty("scimType").GetString());
        Assert.Equal(HttpStatusCode.OK, (await ExchangeAsync()).Status);

        body["tokenEndpointAuthMethod"] = ClientAuthMethods.None;
        var withoutSecret = await SendAsync(client, HttpMethod.Put, uri, body, privileged: true);
        Assert.Equal(HttpStatusCode.OK, withoutSecret.Status);
        Assert.Equal(ClientAuthMethods.None, withoutSecret.Json().GetProperty("tokenEndpointAuthMethod").GetString());

        body["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretBasic;
        body["grantTypes"] = new[] { GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode };
        body["scope"] = "api";
        var restoredBasic = await SendAsync(client, HttpMethod.Put, uri, body);
        Assert.Equal(HttpStatusCode.OK, restoredBasic.Status);
        Assert.Equal(ClientAuthMethods.ClientSecretBasic, restoredBasic.Json().GetProperty("tokenEndpointAuthMethod").GetString());
        var after = await ExchangeAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);
        Assert.Equal(OAuthErrors.InvalidClient, after.Json().GetProperty("error").GetString());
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

    private static void AssertRedacted(JsonElement root) {
        foreach (var field in new[] { "clientSecret", "clientSecretExpiresAt", "registrationAccessToken", "registrationClientUri", "accessToken", "refreshToken", "password" }) {
            Assert.False(root.TryGetProperty(field, out _));
        }
    }

}
