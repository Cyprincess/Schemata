using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class DiscoveryEndpointShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public DiscoveryEndpointShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Discovery_Returns_Installed_Endpoints_And_Usable_Oidc_Capabilities() {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/.well-known/openid-configuration");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var root = json.RootElement;

        Assert.Equal("https://localhost", root.GetProperty("issuer").GetString());
        Assert.Equal("https://localhost/Connect/Token", root.GetProperty("token_endpoint").GetString());
        Assert.Equal("https://localhost/.well-known/jwks", root.GetProperty("jwks_uri").GetString());
        Assert.Equal("code", Assert.Single(root.GetProperty("response_types_supported").EnumerateArray()).GetString());
        Assert.Equal("public", Assert.Single(root.GetProperty("subject_types_supported").EnumerateArray()).GetString());
        Assert.Equal("RS256", Assert.Single(root.GetProperty("id_token_signing_alg_values_supported").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Discovery_WithEnabledGrantFlows_AdvertisesClientCredentialsAndRefreshToken() {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/.well-known/openid-configuration");
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var grants   = json.RootElement.GetProperty("grant_types_supported");

        Assert.Contains(grants.EnumerateArray(), grant => grant.GetString() == "client_credentials");
        Assert.Contains(grants.EnumerateArray(), grant => grant.GetString() == "refresh_token");
    }

    [Theory]
    [InlineData("Testing", "https://localhost", "https://localhost")]
    [InlineData("RootIssuerWithSlash", "https://localhost/", "https://localhost")]
    [InlineData("RootIssuerWithExplicitPort", "HTTPS://LocalHost:443/", "HTTPS://LocalHost:443")]
    public async Task Publish_Anonymous_Metadata_And_Keys_With_The_Configured_Root_Issuer_Spelling(
        string environment,
        string issuer,
        string origin
    ) {
        using var factory = _factory.WithEnvironment(environment).WithServices(services =>
            services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder(SchemataAuthorizationSchemes.Bearer)
                .RequireAuthenticatedUser()
                .Build()));
        using var client = factory.CreateClient();
        using var oidcResponse  = await client.GetAsync("/.well-known/openid-configuration");
        using var oauthResponse = await client.GetAsync("/.well-known/oauth-authorization-server");
        using var jwksResponse  = await client.GetAsync("/.well-known/jwks");

        Assert.Equal(HttpStatusCode.OK, oidcResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, oauthResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, jwksResponse.StatusCode);

        using var oidc  = await JsonDocument.ParseAsync(await oidcResponse.Content.ReadAsStreamAsync());
        using var oauth = await JsonDocument.ParseAsync(await oauthResponse.Content.ReadAsStreamAsync());
        using var jwks  = await JsonDocument.ParseAsync(await jwksResponse.Content.ReadAsStreamAsync());

        foreach (var metadata in new[] { oidc.RootElement, oauth.RootElement }) {
            Assert.Equal(issuer, metadata.GetProperty("issuer").GetString());
            Assert.Equal(origin + "/Connect/Token", metadata.GetProperty("token_endpoint").GetString());
            Assert.Equal(origin + "/.well-known/jwks", metadata.GetProperty("jwks_uri").GetString());
        }

        var oidcGrants = oidc.RootElement.GetProperty("grant_types_supported").EnumerateArray()
                              .Select(value => value.GetString()).OrderBy(value => value);
        var oauthGrants = oauth.RootElement.GetProperty("grant_types_supported").EnumerateArray()
                                .Select(value => value.GetString()).OrderBy(value => value);
        Assert.Equal(oidcGrants, oauthGrants);
        Assert.NotEmpty(jwks.RootElement.GetProperty("keys").EnumerateArray());
    }

    [Theory]
    [InlineData("WellKnownBeforeAuthorization")]
    [InlineData("WellKnownAfterAuthorization")]
    public async Task Serve_Host_And_Authorization_Well_Known_Entries_Regardless_Of_Feature_Order(string environment) {
        using var factory = _factory.WithEnvironment(environment);
        using var client = factory.CreateClient();

        Assert.Equal("host policy", await client.GetStringAsync("/.well-known/test-policy"));
        foreach (var path in new[] { "/.well-known/openid-configuration", "/.well-known/oauth-authorization-server" }) {
            using var response = JsonDocument.Parse(await client.GetStringAsync(path));
            Assert.Equal("https://localhost", response.RootElement.GetProperty("issuer").GetString());
        }
        using var jwks = JsonDocument.Parse(await client.GetStringAsync("/.well-known/jwks"));
        Assert.NotEmpty(jwks.RootElement.GetProperty("keys").EnumerateArray());
    }

    [Fact]
    public async Task Serve_The_Last_Host_Mapping_Of_An_Authorization_Suffix() {
        using var factory = _factory.WithEnvironment("WellKnownWithOverride");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("host metadata", await response.Content.ReadAsStringAsync());
    }
}
