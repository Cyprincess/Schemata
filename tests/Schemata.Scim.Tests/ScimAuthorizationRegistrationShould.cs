using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Tests;

[Trait("Layer", "Unit")]
public sealed class ScimAuthorizationRegistrationShould
{
    [Fact]
    public void Activate_Authentication_And_Authorization_Independently() {
        var authOnly = new ServiceCollection();
        var builder = new SchemataScimBuilder(new(), authOnly);
        Assert.IsAssignableFrom<IResourceBuilder>(builder);
        builder.WithAuthentication("Bearer");

        Assert.Contains(authOnly, d => d.ServiceType == typeof(ScimAuthenticationPolicy));
        Assert.DoesNotContain(authOnly, d => d.ServiceType == typeof(ScimAuthorizationPolicy));

        var authzOnly = new ServiceCollection();
        new SchemataScimBuilder(new(), authzOnly).WithAuthorization();

        Assert.DoesNotContain(authzOnly, d => d.ServiceType == typeof(ScimAuthenticationPolicy));
        Assert.Contains(authzOnly, d => d.ServiceType == typeof(ScimAuthorizationPolicy));
    }

    [Fact]
    public void Collect_Conjunctive_String_Equalities_For_Filter_Pushdown() {
        var filter = ScimFilterParser.Parse(
            "userName eq \"Alice\" and (externalId eq \"ext-1\" and (meta.created eq \"2025-01-01\" or active eq true))",
            8192,
            32,
            256,
            [ScimSchemaRegistry.CoreUser]);

        var userNames = new List<string>();
        var externalIds = new List<string>();
        ScimFilterPushdown.CollectEqualities(filter, "username", userNames);
        ScimFilterPushdown.CollectEqualities(filter, "externalId", externalIds);

        Assert.Equal(["Alice"], userNames);
        Assert.Equal(["ext-1"], externalIds);
    }

    [Fact]
    public async Task Unprotected_Host_Does_Not_Enforce_Authentication_Or_Authorizer() {
        var authorizer = new Mock<IScimProvisioningAuthorizer>(MockBehavior.Strict);
        using var host = await StartHostAsync(withAuth: false, withAuthz: false, authorizer.Object);
        using var client = host.GetTestClient();

        using var list = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);

        using var create = await client.PostAsync("/scim/v2/Users",
            new StringContent($"{{\"schemas\":[\"{ScimConstants.UserSchema}\"],\"userName\":\"anon\"}}", Encoding.UTF8, ScimConstants.MediaType));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        authorizer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Protected_Host_Enforces_Authentication_And_Authorizer_On_OptIn() {
        var authorizer = new Mock<IScimProvisioningAuthorizer>();
        authorizer.Setup(a => a.CanWriteAsync(It.IsAny<ClaimsPrincipal>(), "User", "create", It.IsAny<CancellationToken>()))
                  .ReturnsAsync(false);

        using var host = await StartHostAsync(withAuth: true, withAuthz: true, authorizer.Object);
        using var client = host.GetTestClient();

        using var anonymous = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Add("X-Test-Auth", "yes");
        using var read = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        using var denied = await client.PostAsync("/scim/v2/Users",
            new StringContent("{\"userName\":\"denied\"}", Encoding.UTF8, ScimConstants.MediaType));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Custom_Scheme_Authentication_Returns_Scim_401_And_Preserves_501_Discovery_Endpoints() {
        using var host = await new HostBuilder()
                    .ConfigureWebHost(web => web.UseTestServer()
                                                .ConfigureServices(services => {
                                                    services.AddControllers();
                                                    services.AddSchemataScim();
                                                    services.AddSingleton<IScimResourceHandler, StubUserHandler>();
                                                    services.AddSingleton(Mock.Of<IRepository<ScimProvisioningBinding>>());
                                                    services.AddAuthentication("Fallback")
                                                            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, FallbackSchemeHandler>("Fallback", _ => { })
                                                            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, CustomSchemeHandler>("CustomScheme", _ => { });
                                                    new SchemataScimBuilder(new(), services).WithAuthentication("CustomScheme");
                                                })
                                                .Configure(app => {
                                                    app.UseSchemataScimErrors();
                                                    app.UseRouting();
                                                    app.UseAuthentication();
                                                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                                                }))
                    .StartAsync();

        using var client = host.GetTestClient();

        using var anonymous = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(ScimConstants.MediaType, anonymous.Content.Headers.ContentType?.MediaType);
        var unauthBody = JsonNode.Parse(await anonymous.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("401", unauthBody["status"]?.GetValue<string>());
        Assert.Equal("CustomScheme", Assert.Single(anonymous.Headers.WwwAuthenticate).Scheme);

        using var me = await client.GetAsync("/scim/v2/Me");
        Assert.Equal(HttpStatusCode.NotImplemented, me.StatusCode);
        Assert.Equal(ScimConstants.MediaType, me.Content.Headers.ContentType?.MediaType);
        var meBody = JsonNode.Parse(await me.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("501", meBody["status"]?.GetValue<string>());

        using var bulk = await client.PostAsync("/scim/v2/Bulk", new StringContent("{}", Encoding.UTF8, ScimConstants.MediaType));
        Assert.Equal(HttpStatusCode.NotImplemented, bulk.StatusCode);

        using var rootSearch = await client.PostAsync("/scim/v2/.search", new StringContent("{}", Encoding.UTF8, ScimConstants.MediaType));
        Assert.Equal(HttpStatusCode.NotImplemented, rootSearch.StatusCode);

        client.DefaultRequestHeaders.Add("X-Custom-Scim", "alice");
        using var authedList = await client.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.OK, authedList.StatusCode);

        using var authedCreate = await client.PostAsync("/scim/v2/Users",
            new StringContent($"{{\"schemas\":[\"{ScimConstants.UserSchema}\"],\"userName\":\"alice\"}}", Encoding.UTF8, ScimConstants.MediaType));
        Assert.Equal(HttpStatusCode.Created, authedCreate.StatusCode);
    }

    private sealed class FallbackSchemeHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }

    private sealed class CustomSchemeHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() {
            var subject = Request.Headers["X-Custom-Scim"].FirstOrDefault();
            if (string.IsNullOrEmpty(subject)) {
                return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "CustomScheme"));
            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(new(principal, "CustomScheme")));
        }

        protected override Task HandleChallengeAsync(Microsoft.AspNetCore.Authentication.AuthenticationProperties properties) {
            Response.Headers.WWWAuthenticate = "CustomScheme";
            return base.HandleChallengeAsync(properties);
        }
    }

    private static async Task<IHost> StartHostAsync(

        bool withAuth,
        bool withAuthz,
        IScimProvisioningAuthorizer authorizer
    ) {
        return await new HostBuilder()
                    .ConfigureWebHost(web => web.UseTestServer()
                                                .ConfigureServices(services => {
                                                    services.AddControllers();
                                                    services.AddSchemataScim();
                                                    services.AddSingleton<IScimResourceHandler, StubUserHandler>();
                                                    services.AddSingleton(Mock.Of<IRepository<ScimProvisioningBinding>>());
                                                    services.AddSingleton(authorizer);
                                                    var builder = new SchemataScimBuilder(new(), services);
                                                    if (withAuth) builder.WithAuthentication();
                                                    if (withAuthz) builder.WithAuthorization();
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

    private sealed class StubUserHandler : IScimResourceHandler
    {
        public ScimResourceType ResourceType { get; } = new() {
            Id = "User", Name = "User", Endpoint = "/Users", Schema = ScimConstants.UserSchema, Description = "User Account",
        };

        public IReadOnlyList<ScimSchema> Schemas { get; } = [ScimSchemaRegistry.CoreUser];

        public Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult<ScimResource?>(null);

        public Task<ScimSearchResult> SearchAsync(ScimSearchRequest request, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult(ScimFilterPushdown.EmptyResult(request));

        public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult<ScimResource>(new ScimUserResource { Id = Guid.NewGuid().ToString("N"), UserName = body["userName"]?.GetValue<string>() ?? "u" });

        public Task<ScimResource?> ReplaceAsync(string id, JsonObject body, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult<ScimResource?>(null);

        public Task<ScimResource?> PatchAsync(string id, ScimPatchDocument patch, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult<ScimResource?>(null);

        public Task<bool> DeleteAsync(string id, ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult(false);

        private sealed record ScimUserResource() : ScimResource([ScimConstants.UserSchema])
        {
            public string UserName { get; init; } = string.Empty;
        }
    }
}
