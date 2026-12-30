using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public sealed class ExternalRequestUriFlowShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_Par_Rejects_Before_Fetching_External_Request_Object(bool serverPolicy) {
        using var clientKey = RSA.Create(2048);
        var assertion = Mint(clientKey);
        var uri = Commit("https://rp.example/request", assertion);
        var fetches = 0;
        await using var server = await Endpoint(_ => {
            Interlocked.Increment(ref fetches);
            return assertion;
        });
        await using var factory = Factory(server).WithServices(services =>
            services.Configure<PushedAuthorizationRequestsOptions>(options => options.RequireForAllClients = serverPolicy));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, [uri], requirePar: !serverPolicy);

        using var response = await client.GetAsync(Endpoints.Authorize + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(uri));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequest, error.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, fetches);
        if (serverPolicy) {
            foreach (var endpoint in new[] { "/.well-known/openid-configuration", "/.well-known/oauth-authorization-server" }) {
                var discovery = await client.GetFromJsonAsync<JsonElement>(endpoint);
                Assert.True(discovery.GetProperty("request_uri_parameter_supported").GetBoolean());
                Assert.True(discovery.GetProperty("require_pushed_authorization_requests").GetBoolean());
                Assert.False(discovery.GetProperty("request_parameter_supported").GetBoolean());
                Assert.False(discovery.TryGetProperty("require_request_uri_registration", out _));
            }
        }
    }

    [Fact]
    public async Task Retrieve_A_Registered_Https_Object_And_Require_Registration_In_Discovery() {
        using var clientKey = RSA.Create(2048);
        var assertion = Mint(clientKey);
        var uri = Commit("https://rp.example/request", assertion);
        var fetches = 0;
        await using var server = await Endpoint(_ => {
            fetches++;
            return assertion;
        });
        await using var factory = Factory(server);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, [uri]);

        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&response_type=code&scope=openid&request_uri=" + Uri.EscapeDataString(uri));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, fetches);

        using var cached = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&response_type=code&scope=openid&request_uri=" + Uri.EscapeDataString(uri));
        Assert.Equal(HttpStatusCode.Found, cached.StatusCode);
        Assert.Equal(1, fetches);

        foreach (var unregistered in new[] { uri.Replace("rp.example", "RP.example", StringComparison.Ordinal), uri + "x" }) {
            using var rejected = await client.GetAsync(Endpoints.Authorize
                + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(unregistered));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using var error = await JsonDocument.ParseAsync(await rejected.Content.ReadAsStreamAsync());
            Assert.Equal(OAuthErrors.InvalidRequestUri, error.RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(1, fetches);

        using var discovery = await JsonDocument.ParseAsync(
            await client.GetStreamAsync("/.well-known/openid-configuration"));
        Assert.True(discovery.RootElement.GetProperty("request_uri_parameter_supported").GetBoolean());
        Assert.True(discovery.RootElement.GetProperty("require_request_uri_registration").GetBoolean());
    }

    [Theory]
    [InlineData("#", 0)]
    [InlineData("#malformed", 0)]
    [InlineData("", 1)]
    public async Task Reject_Registered_Request_Uri_With_Invalid_Fragment_Or_Oversize_Body(string fragment, int expectedFetches) {
        using var clientKey = RSA.Create(2048);
        var assertion = Mint(clientKey);
        var uri = "https://rp.example/request" + fragment;
        var fetches = 0;
        await using var server = await Endpoint(_ => {
            fetches++;
            return assertion;
        });
        await using var factory = Factory(server).WithServices(services =>
            services.Configure<ExternalRequestObjectOptions>(options => options.MaximumResponseBytes = 128));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, [uri]);

        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(uri));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequestUri, error.RootElement.GetProperty("error").GetString());
        Assert.Equal(expectedFetches, fetches);
    }

    [Fact]
    public async Task A_Changed_Registered_Commitment_Refetches_The_Request_Object() {
        using var clientKey = RSA.Create(2048);
        var original = Mint(clientKey);
        var changed = Mint(clientKey, "NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs");
        const string url = "https://rp.example/request";
        var body = original;
        var fetches = 0;
        await using var server = await Endpoint(_ => {
            fetches++;
            return body;
        });
        await using var factory = Factory(server);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var firstUri = Commit(url, original);
        await SeedRegistration(factory, clientKey, [firstUri]);
        using var first = await client.GetAsync(AuthorizeRequest(firstUri));
        Assert.Equal(HttpStatusCode.Found, first.StatusCode);

        var currentUri = Commit(url, changed);
        using (var scope = factory.Services.CreateScope()) {
            var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var app = await apps.FindByClientIdAsync("code-client");
            Assert.NotNull(app);
            app.RequestUris = [currentUri];
            await apps.UpdateAsync(app);
        }
        using var mismatch = await client.GetAsync(AuthorizeRequest(currentUri));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        using var error = await JsonDocument.ParseAsync(await mismatch.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequestUri, error.RootElement.GetProperty("error").GetString());

        body = changed;
        using var fresh = await client.GetAsync(AuthorizeRequest(currentUri));
        Assert.Equal(HttpStatusCode.Found, fresh.StatusCode);
        Assert.Equal(3, fetches);
    }

    [Theory]
    [InlineData("ExternalWithoutJar", false)]
    [InlineData("CodeExternal", true)]
    public async Task External_Request_Uri_Requires_Both_A_Resolver_And_Shared_Jar(
        string environment, bool removeResolver
    ) {
        await using var factory = new WebAppFactory().WithEnvironment(environment).WithServices(services => {
            if (removeResolver) services.RemoveAll<IExternalRequestObjectResolver>();
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var discovery = await JsonDocument.ParseAsync(await client.GetStreamAsync("/.well-known/openid-configuration"));
        Assert.False(discovery.RootElement.GetProperty("request_uri_parameter_supported").GetBoolean());
        Assert.False(discovery.RootElement.TryGetProperty("require_request_uri_registration", out _));

        using var response = await client.GetAsync(AuthorizeRequest("https://rp.example/request")
            + "&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback&state=s"
            + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");

        var error = response.Headers.Location is { } callback
            ? HttpUtility.ParseQueryString(callback.Query)[Parameters.Error]
            : (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        Assert.Equal(OAuthErrors.RequestUriNotSupported, error);
    }

    [Fact]
    public async Task Reject_Malformed_Retrieved_Content_As_A_Request_Object() {
        using var clientKey = RSA.Create(2048);
        const string uri = "https://rp.example/malformed";
        await using var server = await Endpoint(_ => "not-a-jwt");
        await using var factory = Factory(server);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, [uri]);

        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(uri));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequestObject, error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Keep_Local_Par_Redemption_When_External_Resolution_Is_Enabled() {
        using var clientKey = RSA.Create(2048);
        await using var server = await Endpoint(_ => "unused");
        await using var factory = Factory(server);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, []);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            [Parameters.ClientId] = "code-client",
            [Parameters.ClientSecret] = "code-secret",
            [Parameters.Request] = Mint(clientKey),
        });
        using var pushed = await client.PostAsync(Endpoints.Par, form);
        Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
        using var par = await JsonDocument.ParseAsync(await pushed.Content.ReadAsStreamAsync());
        var requestUri = par.RootElement.GetProperty("request_uri").GetString();
        Assert.NotNull(requestUri);
        Assert.StartsWith(RequestUriPrefixes.Par, requestUri);

        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(requestUri));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
    }

    [Fact]
    public async Task Reject_External_Https_Request_Uri_Without_External_Request_Objects_Feature() {
        await using var factory = new WebAppFactory().WithEnvironment("Jar");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&request_uri=" + Uri.EscapeDataString("https://rp.example/request"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.RequestUriNotSupported, error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Do_Not_Treat_Query_String_Dpop_Jkt_As_Par_Bound_On_External_Request_Uri() {
        using var clientKey = RSA.Create(2048);
        const string queryJkt = "0ZcOCORZNYy-DWpqq30jZyJGHTN0d2HglBV3uiguA4I";
        const string jarJkt   = "NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs";
        var assertionWithoutJkt = Mint(clientKey);
        var assertionWithJkt    = Mint(clientKey, jarJkt);
        var uriWithoutJkt       = Commit("https://rp.example/no-jkt", assertionWithoutJkt);
        var uriWithJkt          = Commit("https://rp.example/with-jkt", assertionWithJkt);

        await using var server = await Endpoint(context =>
            context.Request.Path == "/with-jkt" ? assertionWithJkt : assertionWithoutJkt);
        await using var factory = Factory(server);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SeedRegistration(factory, clientKey, [uriWithoutJkt, uriWithJkt]);

        using var first = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&response_type=code&scope=openid&request_uri=" + Uri.EscapeDataString(uriWithoutJkt)
            + "&dpop_jkt=" + Uri.EscapeDataString(queryJkt));
        Assert.Equal(HttpStatusCode.Found, first.StatusCode);
        var firstCode = HttpUtility.ParseQueryString(first.Headers.Location!.Query)["code"]!;

        using var second = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&response_type=code&scope=openid&request_uri=" + Uri.EscapeDataString(uriWithJkt)
            + "&dpop_jkt=" + Uri.EscapeDataString(queryJkt));
        Assert.Equal(HttpStatusCode.Found, second.StatusCode);
        var secondCode = HttpUtility.ParseQueryString(second.Headers.Location!.Query)["code"]!;

        await using var scope = factory.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        var json   = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var firstInteraction  = await tokens.FindByReferenceIdAsync(firstCode);
        var secondInteraction = await tokens.FindByReferenceIdAsync(secondCode);
        var firstPayload  = JsonSerializer.Deserialize<AuthorizeRequest>(firstInteraction!.Payload!, json)!;
        var secondPayload = JsonSerializer.Deserialize<AuthorizeRequest>(secondInteraction!.Payload!, json)!;

        Assert.Null(firstPayload.DpopJkt);
        Assert.Equal(jarJkt, secondPayload.DpopJkt);
    }

    [Fact]
    public async Task Check_Session_Embeds_Hashed_Origins_And_Invalidates_On_Application_Creation() {
        await using var factory = new WebAppFactory();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var initialHtml = await client.GetStringAsync(Endpoints.CheckSession);
        var seededDigest = OriginDigest("code-client", "https://localhost");
        Assert.Contains($"\"{seededDigest}\"", initialHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("code-client",       initialHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("https://localhost", initialHtml, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope()) {
            var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            await apps.CreateAsync(new() {
                Name         = "check-session-new-app",
                ClientId     = "new-session-client",
                RedirectUris = ["https://new-rp.example/cb"],
            });
        }

        var refreshedHtml = await client.GetStringAsync(Endpoints.CheckSession);
        var newDigest = OriginDigest("new-session-client", "https://new-rp.example");
        Assert.Contains($"\"{newDigest}\"",           refreshedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("new-session-client",   refreshedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("https://new-rp.example", refreshedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_Session_Uses_Custom_Origin_Store_Override() {
        var customDigest = new string('b', 64);
        await using var factory = new WebAppFactory().WithServices(services =>
            services.AddSingleton<ICheckSessionOriginStore>(new CustomOriginStore([customDigest])));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var html = await client.GetStringAsync(Endpoints.CheckSession);
        Assert.Contains($"\"{customDigest}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_Endpoints_Emit_Default_No_Cache_Headers_And_Preserve_Host_Csp() {
        await using var defaultFactory = new WebAppFactory();
        using var defaultClient = defaultFactory.CreateClient(new() { AllowAutoRedirect = false });

        using var defaultResponse = await defaultClient.GetAsync(
            Endpoints.Authorize + "?client_id=code-client&redirect_uri=https://localhost/callback&response_type=code&scope=openid&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");
        Assert.Contains("no-store", defaultResponse.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", defaultResponse.Headers.Pragma.Select(p => p.ToString()));
        Assert.Equal("DENY", Assert.Single(defaultResponse.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("frame-ancestors 'none'", Assert.Single(defaultResponse.Headers.GetValues("Content-Security-Policy")));

        await using var hostCspFactory = new WebAppFactory().WithServices(services =>
            services.Insert(0, ServiceDescriptor.Transient<IStartupFilter, HostCspStartupFilter>()));
        using var hostCspClient = hostCspFactory.CreateClient(new() { AllowAutoRedirect = false });

        using var hostCspResponse = await hostCspClient.GetAsync(
            Endpoints.Authorize + "?client_id=code-client&redirect_uri=https://localhost/callback&response_type=code&scope=openid&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");
        Assert.Equal("default-src 'self'", Assert.Single(hostCspResponse.Headers.GetValues("Content-Security-Policy")));

        await using var customFactory = new WebAppFactory().WithServices(services =>
            services.Configure<SchemataAuthorizationOptions>(options => {
                options.ResponseHeaders.CacheControl          = "private, no-store";
                options.ResponseHeaders.Pragma                = null;
                options.ResponseHeaders.XFrameOptions         = "SAMEORIGIN";
                options.ResponseHeaders.ContentSecurityPolicy = null;
            }));
        using var customClient = customFactory.CreateClient(new() { AllowAutoRedirect = false });

        using var customResponse = await customClient.GetAsync(
            Endpoints.Authorize + "?client_id=code-client&redirect_uri=https://localhost/callback&response_type=code&scope=openid&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");
        Assert.True(customResponse.Headers.CacheControl?.Private);
        Assert.True(customResponse.Headers.CacheControl?.NoStore);
        Assert.Empty(customResponse.Headers.Pragma);
        Assert.Equal("SAMEORIGIN", Assert.Single(customResponse.Headers.GetValues("X-Frame-Options")));
        Assert.False(customResponse.Content.Headers.Contains("Content-Security-Policy"));
        Assert.False(customResponse.Headers.Contains("Content-Security-Policy"));
    }

    private static string AuthorizeRequest(string uri) => Endpoints.Authorize
        + "?client_id=code-client&response_type=code&scope=openid&request_uri=" + Uri.EscapeDataString(uri);

    private static WebAppFactory Factory(WebApplication server) {
        return new WebAppFactory().WithEnvironment("ExternalJar").WithServices(services => {
            services.Configure<JwtSecuredAuthorizationRequestsOptions>(options =>
                options.SigningAlgorithms.Add(SigningAlgorithms.RsaSha256));
            services.AddHttpClient(ExternalRequestObjectResolver.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => server.GetTestServer().CreateHandler());
        });
    }

    private static async Task<WebApplication> Endpoint(Func<HttpContext, string> content) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Run(async context => {
            context.Response.ContentType = "application/oauth-authz-req+jwt";
            await context.Response.WriteAsync(content(context), Encoding.UTF8);
        });
        await app.StartAsync();
        return app;
    }

    private static async Task SeedRegistration(
        WebAppFactory factory,
        RSA clientKey,
        ICollection<string> requestUris,
        bool requirePar = false
    ) {
        await using var scope = factory.Services.CreateAsyncScope();
        var applications = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var application = await applications.FindByClientIdAsync("code-client");
        Assert.NotNull(application);
        application.RequestObjectSigningAlg = SigningAlgorithms.RsaSha256;
        application.RequestUris = requestUris;
        application.RequirePushedAuthorizationRequests = requirePar;
        await applications.UpdateAsync(application);

        var parameters = clientKey.ExportParameters(false);
        var securities = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        await securities.CreateAsync(new() {
            Parent = SecurityParents.Application(application),
            Key = "external-jar-client",
            Kind = SecurityConstants.Kinds.Jwks,
            Usage = SecurityConstants.Usages.Authentication,
            Status = SecurityConstants.Statuses.Valid,
            Value = JsonSerializer.Serialize(new {
                keys = new[] {
                    new {
                        kty = "RSA",
                        kid = "external-jar-client",
                        use = "sig",
                        n = Base64UrlEncoder.Encode(parameters.Modulus!),
                        e = Base64UrlEncoder.Encode(parameters.Exponent!),
                    },
                },
            }),
        });
    }

    private static string Mint(RSA clientKey, string? dpopJkt = null) {
        var claims = new Dictionary<string, object> {
            [Parameters.ClientId] = "code-client",
            [Parameters.RedirectUri] = "https://localhost/callback",
            [Parameters.ResponseType] = ResponseTypes.Code,
            [Parameters.Scope] = Scopes.OpenId,
            [Parameters.State] = "external-jar",
            [Parameters.CodeChallenge] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            [Parameters.CodeChallengeMethod] = "S256",
        };
        if (dpopJkt is not null) {
            claims[Parameters.DpopJkt] = dpopJkt;
        }

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor {
            Issuer = "code-client",
            Audience = "https://localhost",
            Claims = claims,
            SigningCredentials = new(
                new RsaSecurityKey(clientKey) { KeyId = "external-jar-client" },
                SigningAlgorithms.RsaSha256),
        });
    }

    private static string OriginDigest(string clientId, string origin) {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId} {origin}"))).ToLowerInvariant();
    }

    private static string Commit(string uri, string body) {
        return uri + "#" + Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
    }

    private sealed class CustomOriginStore(IReadOnlyCollection<string> digests) : ICheckSessionOriginStore
    {
        public Task<IReadOnlyCollection<string>> GetOriginDigestsAsync(CancellationToken ct = default) {
            return Task.FromResult(digests);
        }

        public void Invalidate() { }
    }

    private sealed class HostCspStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) {
            return app => {
                app.Use(async (context, proceed) => {
                    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'";
                    await proceed();
                });
                next(app);
            };
        }
    }
}
