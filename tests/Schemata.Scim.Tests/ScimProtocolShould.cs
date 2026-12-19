using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimProtocolShould
{
    [Fact]
    public async Task Resource_Operations_Use_Scim_Json_And_Stable_Server_Ids() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var created = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema),
            ["id"] = "client-id",
            ["userName"] = "alice",
            ["displayName"] = "Alice",
            ["unknownOptional"] = "ignored",
            ["groups"] = new JsonArray(new JsonObject { ["value"] = "client-group" }),
        });
        var createdBody = await ReadAsync(created);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(ScimConstants.MediaType, created.Content.Headers.ContentType?.MediaType);
        Assert.NotEqual("client-id", createdBody["id"]?.GetValue<string>());
        Assert.Equal("alice", createdBody["userName"]?.GetValue<string>());
        Assert.False(createdBody.ContainsKey("unknownOptional"));
        Assert.False(createdBody.ContainsKey("groups"));
        Assert.Equal(createdBody["meta"]?["location"]?.GetValue<string>(), created.Headers.Location?.ToString());
        Assert.False(createdBody["meta"]!.AsObject().ContainsKey("version"));

        var id = createdBody["id"]!.GetValue<string>();
        using var replaced = await SendAsync(client, HttpMethod.Put, $"/scim/v2/Users/{id}", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema),
            ["id"] = "replacement-id",
            ["userName"] = "alice-renamed",
            ["displayName"] = "Replacement",
            ["groups"] = new JsonArray(new JsonObject { ["value"] = "client-group" }),
        });
        var replacedBody = await ReadAsync(replaced);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(id, replacedBody["id"]?.GetValue<string>());
        Assert.Equal("alice-renamed", replacedBody["userName"]?.GetValue<string>());
        Assert.False(replacedBody.ContainsKey("groups"));

        using var patched = await SendAsync(client, HttpMethod.Patch, $"/scim/v2/Users/{id}", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.PatchOpSchema),
            ["Operations"] = new JsonArray(new JsonObject { ["op"] = "replace", ["path"] = "displayName", ["value"] = "Patched" }),
        });
        Assert.Equal("Patched", (await ReadAsync(patched))["displayName"]?.GetValue<string>());

        using var deleted = await client.DeleteAsync($"/scim/v2/Users/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await client.GetAsync($"/scim/v2/Users/{id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Reject_Invalid_Intermediate_Patch_And_Selectors_Without_Changing_Resource() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");
        var id = await CreateUserAsync(client, "alice");
        var item = $"/scim/v2/Users/{id}";

        using var invalidPatch = await SendAsync(client, HttpMethod.Patch, item, new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.PatchOpSchema),
            ["Operations"] = new JsonArray(
                new JsonObject { ["op"] = "replace", ["path"] = "displayName", ["value"] = 7 },
                new JsonObject { ["op"] = "replace", ["path"] = "displayName", ["value"] = "Changed" }),
        });
        await AssertErrorAsync(invalidPatch, HttpStatusCode.BadRequest, ScimConstants.InvalidValue);

        using var invalidProjection = await SendAsync(client, HttpMethod.Put, item + "?attributes=meta.unknown", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema),
            ["userName"] = "alice",
            ["displayName"] = "Changed",
        });
        await AssertErrorAsync(invalidProjection, HttpStatusCode.BadRequest, ScimConstants.InvalidValue);

        using var current = await client.GetAsync(item);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal("alice", (await ReadAsync(current))["displayName"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("PATCH", "/scim/v2/Users/alice", "urn:ietf:params:scim:api:messages:2.0:PatchOp", "Operations")]
    [InlineData("POST", "/scim/v2/Users/.search", "urn:ietf:params:scim:api:messages:2.0:SearchRequest", "attributes")]
    public async Task Reject_Wrong_Request_Field_Type_As_InvalidSyntax(string method, string path, string schema, string field) {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var response = await SendAsync(client, new HttpMethod(method), path, new JsonObject {
            ["schemas"] = new JsonArray(schema),
            [field] = 7,
        });
        await AssertErrorAsync(response, HttpStatusCode.BadRequest, ScimConstants.InvalidSyntax);
    }

    [Fact]
    public async Task Reject_Missing_Create_Schema_And_Project_Metadata_Consistently() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var missing = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject { ["userName"] = "alice" });
        await AssertErrorAsync(missing, HttpStatusCode.BadRequest, ScimConstants.InvalidSyntax);

        var id = await CreateUserAsync(client, "alice");
        using var item = await client.GetAsync($"/scim/v2/Users/{id}?attributes=meta.location,meta.resourceType");
        using var list = await client.GetAsync("/scim/v2/Users?attributes=meta.location,meta.resourceType");
        var itemMeta = (await ReadAsync(item))["meta"]!.AsObject();
        var listMeta = Assert.Single((await ReadAsync(list))["Resources"]!.AsArray())!["meta"]!.AsObject();
        Assert.EndsWith($"/scim/v2/Users/{id}", itemMeta["location"]?.GetValue<string>());
        Assert.Equal("User", itemMeta["resourceType"]?.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(itemMeta, listMeta));

        using var excluded = await client.GetAsync($"/scim/v2/Users/{id}?excludedAttributes=meta.location");
        var excludedMeta = (await ReadAsync(excluded))["meta"]!.AsObject();
        Assert.Equal("User", excludedMeta["resourceType"]?.GetValue<string>());
        Assert.False(excludedMeta.ContainsKey("location"));
    }

    [Fact]
    public async Task Empty_And_Paginated_Searches_Return_ListResponses() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using (var empty = await client.GetAsync("/scim/v2/Users")) {
            var body = await ReadAsync(empty);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Equal(0, body["totalResults"]?.GetValue<int>());
            Assert.Equal(0, body["Resources"]?.AsArray().Count);
        }

        await CreateUserAsync(client, "alice");
        await CreateUserAsync(client, "bob");

        using var zero = await client.GetAsync("/scim/v2/Users?startIndex=0&count=0");
        var zeroBody = await ReadAsync(zero);
        Assert.Equal(1, zeroBody["startIndex"]?.GetValue<int>());
        Assert.Equal(2, zeroBody["totalResults"]?.GetValue<int>());
        Assert.Equal(0, zeroBody["itemsPerPage"]?.GetValue<int>());
        Assert.Empty(zeroBody["Resources"]!.AsArray());

        using var negative = await client.GetAsync("/scim/v2/Users?count=-4");
        Assert.Equal(0, (await ReadAsync(negative))["Resources"]?.AsArray().Count);

        using var search = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users/.search", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.SearchRequestSchema),
            ["filter"] = "userName eq \"ALICE\"",
            ["attributes"] = new JsonArray("userName"),
        });
        var searchBody = await ReadAsync(search);
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        Assert.Equal(1, searchBody["totalResults"]?.GetValue<int>());
        Assert.Equal("alice", searchBody["Resources"]?[0]?["userName"]?.GetValue<string>());
        Assert.False(searchBody["Resources"]![0]!.AsObject().ContainsKey("displayName"));
    }

    [Fact]
    public async Task Put_Does_Not_Create_A_Missing_Resource() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var response = await SendAsync(client, HttpMethod.Put, "/scim/v2/Users/missing", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema), ["userName"] = "new-user",
        });
        var body = await ReadAsync(response);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ScimConstants.ErrorSchema, body["schemas"]?[0]?.GetValue<string>());
        using var list = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(0, (await ReadAsync(list))["totalResults"]?.GetValue<int>());
    }

    [Fact]
    public async Task Authentication_Uniqueness_And_Malformed_Filter_Errors_Have_Exact_Shapes() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();

        using (var anonymous = await client.GetAsync("/scim/v2/Users")) {
            await AssertErrorAsync(anonymous, HttpStatusCode.Unauthorized, null);
        }

        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");
        await CreateUserAsync(client, "alice");
        using (var duplicate = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema), ["userName"] = "ALICE",
        })) {
            await AssertErrorAsync(duplicate, HttpStatusCode.Conflict, ScimConstants.Uniqueness);
        }

        using (var malformed = await client.GetAsync("/scim/v2/Users?filter=userName%20regex%20%22alice%22")) {
            await AssertErrorAsync(malformed, HttpStatusCode.BadRequest, ScimConstants.InvalidFilter);
        }
    }

    [Fact]
    public async Task Non_User_Resource_Posting_Password_Is_Not_Rejected_By_Shared_Controller() {
        using var host = await StartHostAsync(services => services.AddSingleton<IScimResourceHandler, InMemoryDeviceHandler>());
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var created = await SendAsync(client, HttpMethod.Post, "/scim/v2/Devices", new JsonObject {
            ["schemas"] = new JsonArray(InMemoryDeviceHandler.DeviceSchemaUri),
            ["displayName"] = "edge-gateway",
            ["password"] = "device-secret",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await ReadAsync(created);
        var id = createdBody["id"]!.GetValue<string>();

        using var replaced = await SendAsync(client, HttpMethod.Put, $"/scim/v2/Devices/{id}", new JsonObject {
            ["schemas"] = new JsonArray(InMemoryDeviceHandler.DeviceSchemaUri),
            ["displayName"] = "edge-gateway-2",
            ["password"] = "device-secret-2",
        });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);

        using var patched = await SendAsync(client, HttpMethod.Patch, $"/scim/v2/Devices/{id}", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.PatchOpSchema),
            ["Operations"] = new JsonArray(new JsonObject { ["op"] = "replace", ["path"] = "password", ["value"] = "device-secret-3" }),
        });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
    }

    [Fact]
    public async Task Unsupported_Capabilities_Return_Scim_Errors_Without_Advertising_Extensions() {
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        foreach (var path in new[] { "/scim/v2/Bulk", "/scim/v2/.search", "/scim/v2/Me" }) {
            using var response = await SendAsync(client, HttpMethod.Post, path, new JsonObject());
            Assert.Equal(ScimConstants.MediaType, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(ScimConstants.ErrorSchema, (await ReadAsync(response))["schemas"]?[0]?.GetValue<string>());
        }

        using var discovery = await client.GetAsync("/scim/v2/ServiceProviderConfig");
        var config = await ReadAsync(discovery);
        Assert.False(config["bulk"]!["supported"]?.GetValue<bool>());
        Assert.False(config["sort"]!["supported"]?.GetValue<bool>());
        Assert.False(config["changePassword"]!["supported"]?.GetValue<bool>());
        Assert.False(config["etag"]!["supported"]?.GetValue<bool>());
        Assert.False(config["meta"]!.AsObject().ContainsKey("version"));

        using var schema = await client.GetAsync("/scim/v2/Schemas");
        Assert.DoesNotContain(ScimConstants.EnterpriseUserSchema, (await ReadAsync(schema))["Resources"]!.AsArray()
            .Select(resource => resource!["id"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Request_Limits_Are_Enforced_Before_Handler_Execution() {
        using var host = await StartHostAsync(services => services.Configure<ScimServiceProviderOptions>(options => {
            options.MaxPatchOperations = 1;
            options.MaxFilterLength = 16;
        }));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");
        await CreateUserAsync(client, "alice");

        using var filter = await client.GetAsync("/scim/v2/Users?filter=userName%20eq%20%22alice%22");
        await AssertErrorAsync(filter, HttpStatusCode.BadRequest, ScimConstants.InvalidFilter);

        using var patch = await SendAsync(client, HttpMethod.Patch, "/scim/v2/Users/alice", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.PatchOpSchema),
            ["Operations"] = new JsonArray(
                new JsonObject { ["op"] = "replace", ["path"] = "displayName", ["value"] = "One" },
                new JsonObject { ["op"] = "replace", ["path"] = "displayName", ["value"] = "Two" }),
        });
        await AssertErrorAsync(patch, HttpStatusCode.BadRequest, ScimConstants.InvalidValue);
    }

    [Fact]
    public async Task Oversized_Bodies_Return_413_Before_Provisioning() {
        using var host = await StartHostAsync(services => services.Configure<ScimServiceProviderOptions>(options => options.MaxRequestBodySize = 64));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using var response = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject {
            ["userName"] = new string('a', 128),
        });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(ScimConstants.ErrorSchema, (await ReadAsync(response))["schemas"]?[0]?.GetValue<string>());
        using var list = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(0, (await ReadAsync(list))["totalResults"]?.GetValue<int>());
    }

    [Fact]
    public async Task Streamed_Oversized_Body_Without_Content_Length_Returns_413_Before_Provisioning() {
        using var host = await StartHostAsync(services => services.Configure<ScimServiceProviderOptions>(options => options.MaxRequestBodySize = 64));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        var payload = Encoding.UTF8.GetBytes(new JsonObject {
            ["userName"] = new string('a', 128),
        }.ToJsonString());
        var request = new HttpRequestMessage(HttpMethod.Post, "/scim/v2/Users") {
            Content = new UnsizedJsonContent(payload),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ScimConstants.MediaType));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(ScimConstants.ErrorSchema, (await ReadAsync(response))["schemas"]?[0]?.GetValue<string>());
        using var list = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(0, (await ReadAsync(list))["totalResults"]?.GetValue<int>());
    }

    [Fact]
    public async Task Writable_MaxRequestBodySize_Feature_Is_Configured_And_413_BadHttpRequest_Is_Mapped() {
        var feature = new WritableMaxBodySizeFeature();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(services => {
                    services.AddRouting();
                    services.AddControllers();
                    services.AddSchemataScim();
                    services.Configure<ScimServiceProviderOptions>(options => options.MaxRequestBodySize = 64);
                })
                .Configure(app => {
                    app.Use((context, next) => {
                        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
                        return next();
                    });
                    app.UseSchemataScimErrors();
                    app.Run(_ => throw new BadHttpRequestException("Body too large", StatusCodes.Status413PayloadTooLarge));
                }))
            .StartAsync();
        using var client = host.GetTestClient();

        var payload = Encoding.UTF8.GetBytes("{\"userName\":\"alice\"}");
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/scim/v2/Users") {
            Content = new UnsizedJsonContent(payload),
        });

        Assert.Equal(64, feature.MaxRequestBodySize);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(ScimConstants.ErrorSchema, (await ReadAsync(response))["schemas"]?[0]?.GetValue<string>());
    }

    [Fact]
    public async Task Custom_BasePath_Applies_To_Resource_And_Unsupported_Routes() {
        using var host = await StartHostAsync(services => services.Configure<ScimServiceProviderOptions>(options => options.BasePath = "/custom/scim"));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using (var search = await SendAsync(client, HttpMethod.Post, "/custom/scim/Users/.search", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.SearchRequestSchema),
        })) {
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            Assert.Equal(0, (await ReadAsync(search))["totalResults"]?.GetValue<int>());
        }

        foreach (var path in new[] { "/custom/scim/.search", "/custom/scim/Bulk", "/custom/scim/Me" }) {
            using var response = await SendAsync(client, HttpMethod.Post, path, new JsonObject());
            Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
            Assert.Equal(ScimConstants.ErrorSchema, (await ReadAsync(response))["schemas"]?[0]?.GetValue<string>());
        }

        foreach (var path in new[] { "/scim/v2/Users/.search", "/scim/v2/.search", "/scim/v2/Bulk", "/scim/v2/Me" }) {
            using var response = await SendAsync(client, HttpMethod.Post, path, new JsonObject());
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Scoped_Handlers_Are_Resolved_Per_Request_For_Route_Selection_And_Invocation() {
        using var host = await StartHostAsync(scopedHandler: true);
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");

        using (var created = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject {
            ["SCHEMAS"] = new JsonArray(ScimConstants.UserSchema), ["USERNAME"] = "scoped-user",
        })) {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal("scoped-user", (await ReadAsync(created))["userName"]?.GetValue<string>());
        }

        using var list = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(0, (await ReadAsync(list))["totalResults"]?.GetValue<int>());
    }

    private static async Task<IHost> StartHostAsync(Action<IServiceCollection>? configure = null, bool scopedHandler = false) {
        return await new HostBuilder()
                    .ConfigureWebHost(web => web.UseEnvironment(scopedHandler ? Environments.Development : Environments.Production)
                                               .UseTestServer()
                                               .ConfigureServices(services => {
                                                    services.AddRouting();
                                                    services.AddControllers();
                                                    services.AddSchemataScim();
                                                    services.AddSingleton<ScimAuthenticationPolicy>();
                                                    if (scopedHandler) {

                                                        services.AddScoped<IScimResourceHandler, InMemoryUserHandler>();
                                                        services.AddSingleton(Mock.Of<IRepository<ScimProvisioningBinding>>());
                                                    } else {
                                                        services.AddSingleton<IScimResourceHandler, InMemoryUserHandler>();
                                                    }
                                                    configure?.Invoke(services);
                                                })
                                               .Configure(app => {
                                                    app.UseSchemataScimErrors();
                                                    app.UseRouting();
                                                    app.Use(async (context, next) => {
                                                        if (context.Request.Headers.ContainsKey("X-Test-Auth")) {
                                                            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "test")], "test"));
                                                        }
                                                        await next();
                                                    });
                                                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                                                }))
                    .StartAsync();
    }

    private static async Task<string> CreateUserAsync(HttpClient client, string userName) {
        using var response = await SendAsync(client, HttpMethod.Post, "/scim/v2/Users", new JsonObject {
            ["schemas"] = new JsonArray(ScimConstants.UserSchema), ["userName"] = userName, ["displayName"] = userName,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response))["id"]!.GetValue<string>();
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, JsonObject body) {
        var request = new HttpRequestMessage(method, path) {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, ScimConstants.MediaType),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ScimConstants.MediaType));
        return client.SendAsync(request);
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response) {
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string? scimType) {
        var body = await ReadAsync(response);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(ScimConstants.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(ScimConstants.ErrorSchema, body["schemas"]?[0]?.GetValue<string>());
        Assert.Equal(((int)status).ToString(), body["status"]?.GetValue<string>());
        Assert.Equal(scimType, body["scimType"]?.GetValue<string>());
    }

    private sealed record JsonScimResource() : ScimResource([ScimConstants.UserSchema])
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement> Attributes { get; init; } = new();
    }

    private sealed class InMemoryUserHandler : IScimResourceHandler
    {
        private readonly Dictionary<string, JsonObject> _resources = new(StringComparer.Ordinal);

        public ScimResourceType ResourceType { get; } = new() {
            Id = "User", Name = "User", Endpoint = "/Users", Schema = ScimConstants.UserSchema, Description = "User Account",
        };

        public IReadOnlyList<ScimSchema> Schemas { get; } = [ScimSchemaRegistry.CoreUser];

        public Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
            return Task.FromResult(_resources.TryGetValue(id, out var resource) ? ToResource(resource) : null);
        }

        public Task<ScimSearchResult> SearchAsync(ScimSearchRequest request, ClaimsPrincipal principal, CancellationToken ct) {
            var matches = _resources.Values.Where(resource => request.FilterExpression is null
                    || ScimFilterEvaluator.Matches(request.FilterExpression, resource))
                .OrderBy(resource => resource["id"]?.GetValue<string>(), StringComparer.Ordinal)
                .ToList();
            var page = matches.Skip(request.StartIndex - 1).Take(request.Count).Select(resource => ToResource(resource)!).ToList();
            return Task.FromResult(new ScimSearchResult {
                TotalResults = matches.Count,
                StartIndex = request.StartIndex,
                Resources = page,
            });
        }

        public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
            var userName = body["userName"]?.GetValue<string>() ?? throw new ScimProtocolException(400, ScimConstants.InvalidValue, "userName is required.");
            if (_resources.Values.Any(resource => string.Equals(resource["userName"]?.GetValue<string>(), userName, StringComparison.OrdinalIgnoreCase))) {
                throw new ScimProtocolException(409, ScimConstants.Uniqueness, "userName must be unique.");
            }

            var resource = body.DeepClone().AsObject();
            resource["id"] = Guid.NewGuid().ToString("N");
            _resources.Add(resource["id"]!.GetValue<string>(), resource);
            return Task.FromResult(ToResource(resource)!);
        }

        public Task<ScimResource?> ReplaceAsync(string id, JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
            if (!_resources.TryGetValue(id, out var current)) {
                return Task.FromResult<ScimResource?>(null);
            }

            var resource = body.DeepClone().AsObject();
            resource["id"] = id;
            resource["schemas"] = current["schemas"]?.DeepClone();
            _resources[id] = resource;
            return Task.FromResult(ToResource(resource));
        }

        public Task<ScimResource?> PatchAsync(string id, ScimPatchDocument patch, ClaimsPrincipal principal, CancellationToken ct) {
            if (!_resources.TryGetValue(id, out var current)) {
                return Task.FromResult<ScimResource?>(null);
            }

            var resource = ScimPatchProcessor.Apply(current, patch, Schemas);
            _resources[id] = resource;
            return Task.FromResult(ToResource(resource));
        }

        public Task<bool> DeleteAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
            return Task.FromResult(_resources.Remove(id));
        }

        private static ScimResource? ToResource(JsonObject? resource) {
            return resource is null ? null : JsonSerializer.Deserialize<JsonScimResource>(resource.ToJsonString(), ScimJson.Options);
        }
    }

    private sealed class WritableMaxBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }

    private sealed class UnsizedJsonContent : HttpContent
    {
        private readonly byte[] _payload;

        public UnsizedJsonContent(byte[] payload) {
            _payload = payload;
            Headers.ContentType = new MediaTypeHeaderValue(ScimConstants.MediaType) { CharSet = "utf-8" };
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) {
            return stream.WriteAsync(_payload, 0, _payload.Length);
        }

        protected override bool TryComputeLength(out long length) {
            length = 0;
            return false;
        }
    }

    private sealed class InMemoryDeviceHandler : IScimResourceHandler
    {
        public const string DeviceSchemaUri = "urn:example:schemas:2.0:Device";

        private static readonly ScimSchema DeviceSchema = new() {
            Id = DeviceSchemaUri,
            Name = "Device",
            Attributes = [
                .. ScimSchemaRegistry.CommonAttributes(),
                new() { Name = "displayName", Type = ScimConstants.StringType },
                new() { Name = "password", Type = ScimConstants.StringType },
            ],
        };

        private readonly Dictionary<string, JsonObject> _resources = new(StringComparer.Ordinal);

        public ScimResourceType ResourceType { get; } = new() {
            Id = "Device", Name = "Device", Endpoint = "/Devices", Schema = DeviceSchemaUri, Description = "Device",
        };

        public IReadOnlyList<ScimSchema> Schemas { get; } = [DeviceSchema];

        public Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) => Task.FromResult<ScimResource?>(null);

        public Task<ScimSearchResult> SearchAsync(ScimSearchRequest request, ClaimsPrincipal principal, CancellationToken ct) {
            return Task.FromResult(new ScimSearchResult { TotalResults = 0, StartIndex = 1, Resources = [] });
        }

        public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
            var resource = body.DeepClone().AsObject();
            var id = Guid.NewGuid().ToString("N");
            resource["id"] = id;
            resource["schemas"] = new JsonArray(DeviceSchemaUri);
            _resources.Add(id, resource);
            return Task.FromResult<ScimResource>(JsonSerializer.Deserialize<JsonScimResource>(resource.ToJsonString(), ScimJson.Options)!);
        }

        public Task<ScimResource?> ReplaceAsync(string id, JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
            if (!_resources.ContainsKey(id)) {
                return Task.FromResult<ScimResource?>(null);
            }

            var resource = body.DeepClone().AsObject();
            resource["id"] = id;
            resource["schemas"] = new JsonArray(DeviceSchemaUri);
            _resources[id] = resource;
            return Task.FromResult<ScimResource?>(JsonSerializer.Deserialize<JsonScimResource>(resource.ToJsonString(), ScimJson.Options)!);
        }

        public Task<ScimResource?> PatchAsync(string id, ScimPatchDocument patch, ClaimsPrincipal principal, CancellationToken ct) {
            if (!_resources.TryGetValue(id, out var current)) {
                return Task.FromResult<ScimResource?>(null);
            }

            var resource = ScimPatchProcessor.Apply(current, patch, Schemas);
            _resources[id] = resource;
            return Task.FromResult<ScimResource?>(JsonSerializer.Deserialize<JsonScimResource>(resource.ToJsonString(), ScimJson.Options)!);
        }

        public Task<bool> DeleteAsync(string id, ClaimsPrincipal principal, CancellationToken ct) => Task.FromResult(_resources.Remove(id));
    }
}

[Trait("Layer", "Unit")]
public sealed class ScimBindingStoreShould
{
    [Fact]
    public async Task Reads_Use_Resource_Domain_And_External_Or_Entity_Identity() {
        var expected = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "external-1", EntityUid = Guid.NewGuid() };
        var rows = new[] {
            expected,
            new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-b", ExternalId = "external-1", EntityUid = Guid.NewGuid() },
        };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>();
        repository.Setup(item => item.SingleOrDefaultAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) =>
                new ValueTask<ScimProvisioningBinding?>(predicate(rows.AsQueryable()).SingleOrDefault()));
        var store = new ScimBindingStore(repository.Object);

        Assert.Same(expected, await store.FindByExternalIdAsync("User", "domain-a", "external-1", CancellationToken.None));
        Assert.Same(expected, await store.FindByEntityUidAsync("User", expected.EntityUid, "domain-a", CancellationToken.None));
        Assert.Null(await store.FindByExternalIdAsync("User", "domain-c", "external-1", CancellationToken.None));
    }

    [Fact]
    public async Task Writes_Join_The_Caller_Transaction_Without_Committing() {
        var repository = new Mock<IRepository<ScimProvisioningBinding>>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        var binding = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "external-1", EntityUid = Guid.NewGuid() };
        repository.Setup(item => item.Join(transaction.Object));
        repository.Setup(item => item.AddAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(item => item.RemoveAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        var store = new ScimBindingStore(repository.Object);

        await store.StageAsync(binding, transaction.Object, CancellationToken.None);
        await store.RemoveAsync(binding, transaction.Object, CancellationToken.None);

        repository.Verify(item => item.Join(transaction.Object), Times.Exactly(2));
        repository.Verify(item => item.AddAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(item => item.RemoveAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        transaction.Verify(item => item.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Batch_Reads_Load_Domain_And_Entity_Sets_Without_N_Plus_One() {
        var uidA = Guid.NewGuid();
        var uidB = Guid.NewGuid();
        var bindingA = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "ext-a", EntityUid = uidA };
        var bindingB = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-b", ExternalId = "ext-b", EntityUid = uidB };
        var rows = new[] { bindingA, bindingB };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>();
        repository.Setup(item => item.ListAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) =>
                AsAsyncEnumerable(predicate(rows.AsQueryable())));
        var store = new ScimBindingStore(repository.Object);

        var byDomain = await store.ListByDomainAsync("User", "domain-a", CancellationToken.None);
        Assert.Single(byDomain);
        Assert.Same(bindingA, byDomain[uidA]);

        var byUidsInDomain = await store.ListByEntityUidsAsync("User", "domain-a", [uidA, uidB], CancellationToken.None);
        Assert.Single(byUidsInDomain);
        Assert.Same(bindingA, byUidsInDomain[uidA]);

        var byUidsAllDomains = await store.ListByEntityUidsAsync("User", [uidA, uidB], CancellationToken.None);
        Assert.Equal(2, byUidsAllDomains.Count);
        Assert.Empty(await store.ListByEntityUidsAsync("User", "domain-a", [], CancellationToken.None));
        Assert.Empty(await store.ListByEntityUidsAsync("User", [], CancellationToken.None));
    }

    [Fact]
    public async Task Transactional_Reads_And_Sync_Join_Caller_Transaction_And_Enforce_Uniqueness() {
        var uidA = Guid.NewGuid();
        var uidB = Guid.NewGuid();
        var existing = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "ext-taken", EntityUid = uidA };
        var rows = new[] { existing };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        repository.Setup(item => item.Join(transaction.Object));
        repository.Setup(item => item.SingleOrDefaultAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) =>
                new ValueTask<ScimProvisioningBinding?>(predicate(rows.AsQueryable()).SingleOrDefault()));
        repository.Setup(item => item.AddAsync(It.IsAny<ScimProvisioningBinding>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(item => item.UpdateAsync(existing, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        var store = new ScimBindingStore(repository.Object);

        Assert.Same(existing, await store.FindByEntityUidAsync("User", uidA, "domain-a", transaction.Object, CancellationToken.None));
        await store.EnsureAvailableAsync("User", "domain-a", "ext-taken", uidA, transaction.Object, CancellationToken.None);
        var conflict = await Assert.ThrowsAsync<ScimProtocolException>(() =>
            store.EnsureAvailableAsync("User", "domain-a", "ext-taken", uidB, transaction.Object, CancellationToken.None));
        Assert.Equal(409, conflict.Status);
        Assert.Equal(ScimConstants.Uniqueness, conflict.ScimType);

        await store.SyncAsync("User", uidB, "domain-a", null, null, transaction.Object, CancellationToken.None);
        await store.SyncAsync("User", uidA, "domain-a", "ext-new", existing, transaction.Object, CancellationToken.None);
        Assert.Equal("ext-new", existing.ExternalId);
        await store.SyncAsync("User", uidA, "domain-a", null, existing, transaction.Object, CancellationToken.None);
        Assert.Null(existing.ExternalId);
        repository.Verify(item => item.AddAsync(
            It.Is<ScimProvisioningBinding>(b => b.EntityUid == uidB && b.ProvisioningDomain == "domain-a" && b.ExternalId == null),
            It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(item => item.UpdateAsync(existing, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Exactly(2));
        repository.Verify(item => item.RemoveAsync(It.IsAny<ScimProvisioningBinding>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        transaction.Verify(item => item.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async IAsyncEnumerable<T> AsAsyncEnumerable<T>(IEnumerable<T> items) {
        await Task.Yield();
        foreach (var item in items) {
            yield return item;
        }
    }
}
