using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Dispatch;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

/// <summary>
///     Behavioral coverage for feature-driven Connect endpoint activation, per issue #139:
///     an optional capability's actions are absent from MVC endpoint discovery when its
///     feature is not installed (404, no dispatch), shared endpoints stay when any owner
///     remains, and an installed capability keeps its actions, policy, and discovery.
/// </summary>
[Trait("Category", "Integration")]
public class EndpointActivationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public EndpointActivationShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Keep_Active_Token_Route_When_Its_Handler_Is_Misconfigured() {
        using var factory = _factory.WithServices(services => services.RemoveAll<TokenEndpoint>());
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/Connect/Token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials",
        }));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Theory]
    [InlineData("NoFlows", false)]
    [InlineData("Testing", false)]
    [InlineData("NoFlows", true)]
    [InlineData("Testing", true)]
    public async Task Advertise_And_Dispatch_A_Consumer_Token_Handler(string environment, bool remote) {
        var handler = new ConsumerTokenHandler();
        var factory = _factory.WithEnvironment(environment).WithServices(services => {
            services.Replace(ServiceDescriptor.Scoped<IRequestHandler<TokenEndpointRequest, AuthorizationResult>>(_ => handler));
            services.AddScoped<IClientAuthentication<SchemataApplication>, CertificateAuthenticator>();
        }).WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var discovery = await client.GetAsync("/.well-known/oauth-authorization-server");
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
            var metadata = await discovery.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("https://localhost/Connect/Token", metadata.GetProperty("token_endpoint").GetString());

            using var request = new HttpRequestMessage(HttpMethod.Post, "/Connect/Token") {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
            };
            request.Headers.TryAddWithoutValidation("x-client-cert", new[] { "first", "second" });
            request.Headers.TryAddWithoutValidation("X-Unlisted", "private");
            using var token = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, token.StatusCode);
            var result = await token.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("first,second", result.GetProperty("handler").GetString());
            Assert.Equal("9007199254740993", result.GetProperty("mixed_value").GetString());
            Assert.Equal(new[] { 1, 2 }, result.GetProperty("numbers").EnumerateArray().Select(n => n.GetInt32()).ToArray());
            Assert.Equal(1, handler.Calls);
        });
    }

    private sealed class ConsumerTokenHandler : IRequestHandler<TokenEndpointRequest, AuthorizationResult>
    {
        public int Calls { get; private set; }

        public async Task<AuthorizationResult> HandleAsync(TokenEndpointRequest request, AdviceContext advice, CancellationToken ct) {
            Calls++;
            var authentication = advice.ServiceProvider.GetRequiredService<IClientAuthenticationService<SchemataApplication>>();
            var client = await authentication.AuthenticateAsync(null, null, request.Headers, ct);
            return AuthorizationResult.Content(new { Handler = client?.Application.ClientId, MixedValue = 9007199254740993L, Numbers = new[] { 1, 2 } });
        }
    }

    [Theory]
    [InlineData(false, null, "schemata.opstate")]
    [InlineData(true, null, "schemata.opstate")]
    [InlineData(false, "custom.schemata.opstate", "custom.schemata.opstate")]
    [InlineData(true, "custom.schemata.opstate", "custom.schemata.opstate")]
    public async Task Serve_Consumer_CheckSession_Without_Session_Management(bool remote, string? configured, string expected) {
        using var absent = _factory.WithEnvironment("NoSession");
        using var absentClient = absent.CreateClient();
        using var missing = await absentClient.GetAsync("/Connect/CheckSession");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var factory = _factory.WithEnvironment("NoSession").WithServices(services => {
            services.AddScoped<IRequestHandler<CheckSessionEndpointRequest, string>, ConsumerCheckSessionHandler>();
            if (configured is not null) {
                services.Configure<Schemata.Authorization.Foundation.Authentication.SessionManagementOptions>(o => o.OpStateCookieName = configured);
            }
        }).WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/Connect/CheckSession");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal($"<p>{expected}</p>", await response.Content.ReadAsStringAsync());
        });
    }

    private sealed class CertificateAuthenticator : IClientAuthentication<SchemataApplication>
    {
        public string Method => "custom_mtls";
        public IReadOnlyCollection<string> HeaderNames => ["X-Client-Cert"];

        public bool Presents(Dictionary<string, List<string?>>? query, Dictionary<string, List<string?>>? form,
            Dictionary<string, List<string?>>? headers) => headers?.ContainsKey("X-Client-Cert") == true;

        public Task<SchemataApplication?> AuthenticateAsync(Dictionary<string, List<string?>>? query,
            Dictionary<string, List<string?>>? form, Dictionary<string, List<string?>>? headers,
            CancellationToken ct, string? endpointAudience = null) =>
            Task.FromResult<SchemataApplication?>(headers is { Count: 1 } && headers.TryGetValue("X-Client-Cert", out var values)
                ? new SchemataApplication { ClientId = string.Join(",", values), TokenEndpointAuthMethod = Method }
                : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Profile_Preserves_Claim_Names_And_Json_Types(bool remote) {
        var factory = _factory.WithServices(services => {
            services.AddScoped<IClaimsAdvisor, MixedClaims>();
            services.AddScoped<IDestinationAdvisor, MixedDestinations>();
        }).WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var scope = factory.Services.CreateScope();
            var signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new("sub", "users/u-1"), new(Claims.ClientId, "code-client"),
            ], "userinfo-test"));
            var issued = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
                [Properties.GrantType] = GrantTypes.AuthorizationCode,
                [Properties.Scope] = "openid",
                [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            }, AuthorizationSignInResponseKind.Token);
            var token = Assert.IsType<TokenResponse>(issued.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
            request.Headers.Authorization = new("Bearer", token.AccessToken);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(7L, result.GetProperty("MixedClaim").GetInt64());
            Assert.Equal(JsonValueKind.False, result.GetProperty("mixed_claim").ValueKind);
            var repeated = result.GetProperty("RepeatedClaim").EnumerateArray().ToArray();
            Assert.Collection(repeated, value => Assert.Equal(1, value.GetInt32()), value => Assert.Equal(2, value.GetInt32()));
        });
    }

    private sealed class MixedClaims : IClaimsAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, List<Claim> claims,
            AuthorizationClaimContext issuance, CancellationToken ct = default) {
            claims.Add(new("MixedClaim", "7", ClaimValueTypes.Integer64));
            claims.Add(new("mixed_claim", "false", ClaimValueTypes.Boolean));
            claims.Add(new("RepeatedClaim", "1", ClaimValueTypes.Integer32));
            claims.Add(new("RepeatedClaim", "2", ClaimValueTypes.Integer32));
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class MixedDestinations : IDestinationAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, Claim claim, HashSet<string> destinations,
            ClaimsPrincipal principal, AuthorizationClaimContext issuance, CancellationToken ct = default) {
            if (claim.Type is "MixedClaim" or "mixed_claim" or "RepeatedClaim") {
                destinations.Add(ClaimDestinations.UserInfo);
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ConsumerCheckSessionHandler : IRequestHandler<CheckSessionEndpointRequest, string>
    {
        public Task<string> HandleAsync(CheckSessionEndpointRequest request, AdviceContext advice, CancellationToken ct) =>
            Task.FromResult($"<p>{request.CookieName}</p>");
    }

    private WebApplicationFactory<ProtocolTestHost> WithoutUserInfo() {
        return _factory.WithWebHostBuilder(builder => builder.UseEnvironment("NoUserInfo"));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Profile_Absent_Without_UseUserInfo(string method) {
        using var factory = WithoutUserInfo();
        using var client  = factory.CreateClient();

        var request  = new HttpRequestMessage(new(method), "/Connect/Profile");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Userinfo_Discovery_Absent_Without_UseUserInfo() {
        using var factory = WithoutUserInfo();
        using var client  = factory.CreateClient();

        var response = await client.GetAsync("/.well-known/openid-configuration");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(document.TryGetProperty("userinfo_endpoint", out _));
    }

    [Fact]
    public async Task Token_Endpoint_Remains_When_Other_Flows_Are_Installed() {
        using var factory = WithoutUserInfo();
        using var client  = factory.CreateClient();

        var response = await client.PostAsync("/Connect/Token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
        }));

        // The route exists (owned by the still-installed code/refresh/client-credentials flows)
        // and the dispatch runs: this host keys no handler for the device grant, so the answer
        // is the exact RFC 6749 §5.2 error, never 404/405/500.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unsupported_grant_type", document.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Token_Absent_And_NotAdvertised_When_No_Flow_Owner_Is_Installed() {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("NoFlows"));
        using var client  = factory.CreateClient();

        var token = await client.PostAsync("/Connect/Token", new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.NotFound, token.StatusCode);

        using var oidc = await client.GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.NotFound, oidc.StatusCode);
        using var oidcPost = await client.PostAsync("/.well-known/openid-configuration", null);
        Assert.Equal(HttpStatusCode.NotFound, oidcPost.StatusCode);
        using var jwks = await client.GetAsync("/.well-known/jwks");
        Assert.Equal(HttpStatusCode.OK, jwks.StatusCode);
        using var discovery = await client.GetAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        var document = await discovery.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(document.TryGetProperty("token_endpoint", out _));
        Assert.Equal(0, document.GetProperty("grant_types_supported").GetArrayLength());
        Assert.False(document.TryGetProperty("code_challenge_methods_supported", out _));
        Assert.Equal(0, document.GetProperty("response_modes_supported").GetArrayLength());
        Assert.False(document.TryGetProperty("scopes_supported", out _));
    }

    [Fact]
    public async Task Profile_Absent_When_No_Flow_Owner_Is_Installed() {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("NoFlows"));
        using var client  = factory.CreateClient();

        var response = await client.GetAsync("/Connect/Profile");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }


    [Theory]
    [InlineData("TokenOnly", false, false, false, false)]
    [InlineData("HistoricalWithoutAuthorize", false, false, false, false)]
    [InlineData("CodeOnly", true, false, false, false)]
    [InlineData("Testing", true, true, false, false)]
    [InlineData("Jar", true, true, true, false)]
    [InlineData("CodeExternal", true, false, true, true)]
    [InlineData("ExternalWithoutJar", true, false, false, false)]
    public async Task Discovery_Profiles_Report_Only_Usable_Endpoints_And_Request_Representations(
        string environment, bool authorize, bool localPar, bool requestObject, bool external
    ) {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var emptyAuthorize = await client.GetAsync(Endpoints.Authorize);
        Assert.Equal(authorize ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound, emptyAuthorize.StatusCode);
        if (authorize) {
            Assert.Null(emptyAuthorize.Headers.Location);
            var error = await emptyAuthorize.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(OAuthErrors.InvalidClient, error.GetProperty(Parameters.Error).GetString());
        }

        using var emptyPar = await client.PostAsync(Endpoints.Par, new FormUrlEncodedContent([]));
        Assert.Equal(localPar ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, emptyPar.StatusCode);
        if (localPar) {
            Assert.Null(emptyPar.Headers.Location);
            var error = await emptyPar.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(OAuthErrors.InvalidClient, error.GetProperty(Parameters.Error).GetString());
            Assert.False(error.TryGetProperty(Parameters.RequestUri, out _));
        }

        const string requested = "?client_id=browser-client&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
                               + "&response_type=code&scope=openid"
                               + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256";
        using var authorizeResult = await client.GetAsync(Endpoints.Authorize + requested);
        Assert.Equal(authorize ? HttpStatusCode.Found : HttpStatusCode.NotFound, authorizeResult.StatusCode);
        if (authorize) {
            Assert.Equal("/interact", authorizeResult.Headers.Location?.AbsolutePath);
        }

        using var parResult = await client.PostAsync(Endpoints.Par, new FormUrlEncodedContent(new Dictionary<string, string> {
            ["client_id"] = "code-client", ["client_secret"] = "code-secret",
            ["redirect_uri"] = "https://localhost/callback", ["response_type"] = "code", ["scope"] = "openid",
            ["code_challenge"] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", ["code_challenge_method"] = "S256",
        }));
        Assert.Equal(localPar ? HttpStatusCode.Created : HttpStatusCode.NotFound, parResult.StatusCode);
        if (localPar) {
            var pushed = await parResult.Content.ReadFromJsonAsync<JsonElement>();
            Assert.StartsWith(RequestUriPrefixes.Par, pushed.GetProperty("request_uri").GetString());
        }

        foreach (var oidc in new[] { false, true }) {
            using var response = await client.GetAsync(oidc
                ? "/.well-known/openid-configuration" : "/.well-known/oauth-authorization-server");
            if (oidc && !authorize) {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                continue;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var document = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(authorize, document.TryGetProperty("authorization_endpoint", out _));
            Assert.Equal("https://localhost" + Endpoints.Token, document.GetProperty("token_endpoint").GetString());
            Assert.Equal(localPar, document.TryGetProperty("pushed_authorization_request_endpoint", out _));
            Assert.Equal(localPar, document.TryGetProperty("registration_endpoint", out _));
            Assert.Equal(requestObject,
                document.TryGetProperty("request_parameter_supported", out var request) && request.GetBoolean());
            Assert.Equal(localPar || external, document.GetProperty("request_uri_parameter_supported").GetBoolean());
            Assert.Equal(external,
                document.TryGetProperty("require_request_uri_registration", out var registration) && registration.GetBoolean());

            var responses = document.GetProperty("response_types_supported").EnumerateArray();
            Assert.Equal(authorize, responses.Any(value => value.GetString() == ResponseTypes.Code));
            var modes = document.GetProperty("response_modes_supported").EnumerateArray();
            Assert.Equal(authorize, modes.Any(value => value.GetString() == ResponseModes.Query));
            Assert.DoesNotContain(modes, value => value.GetString() == ResponseModes.Fragment);
            var grants = document.GetProperty("grant_types_supported").EnumerateArray();
            Assert.Equal(authorize, grants.Any(value => value.GetString() == GrantTypes.AuthorizationCode));
            Assert.DoesNotContain(grants, value => value.GetString() == GrantTypes.Implicit);
            if (!authorize) {
                Assert.Equal(GrantTypes.ClientCredentials, Assert.Single(grants).GetString());
                Assert.False(document.TryGetProperty("id_token_signing_alg_values_supported", out _));
            }
        }
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Profile_Present_With_UseUserInfo(string method) {
        using var client = _factory.CreateClient();

        var request  = new HttpRequestMessage(new(method), "/Connect/Profile");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, value => string.Equals(value.Scheme, "Bearer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Userinfo_Discovery_Present_With_UseUserInfo() {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/.well-known/openid-configuration");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(document.TryGetProperty("userinfo_endpoint", out var endpoint));
        Assert.False(string.IsNullOrWhiteSpace(endpoint.GetString()));
    }
    [Theory]
    [InlineData("GET", "invalid_request")]
    [InlineData("POST", "login_required")]
    [InlineData("DELETE", "invalid_request")]
    public async Task Interaction_Present_With_UseEndSession_Alone(string method, string error) {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("EndSessionOnly"));
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(new(method),
            "/Connect/Interact?code=missing&code_type=urn:schemata:authorization:token-type:logout");
        if (method == "POST") {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["code"]      = "missing",
                ["code_type"] = "urn:schemata:authorization:token-type:logout",
            });
        }

        using var response = await client.SendAsync(request);

        // Dispatch reaches the keyed logout interaction handler: an unknown code reads as
        // invalid_request, and approval without an authenticated subject reads as login_required —
        // never 404 (route missing) or 500 (broken registration).
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(error, document.GetProperty("error").GetString());
    }

}
