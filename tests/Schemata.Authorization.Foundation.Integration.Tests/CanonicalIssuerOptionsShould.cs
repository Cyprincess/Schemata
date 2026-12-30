using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class CanonicalIssuerOptionsShould
{
    [Fact]
    public void Reject_An_Invalid_Issuer_When_The_Options_Are_Resolved() {
        var services = new ServiceCollection();
        services.AddSchemataAuthorizationOptions(options => options.Issuer = "https://localhost/issuer1/");

        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value);
    }

    [Fact]
    public void Preserve_The_Exact_Configured_Issuer_When_The_Options_Are_Resolved() {
        var services = new ServiceCollection();
        services.AddSchemataAuthorizationOptions(options => options.Issuer = "https://localhost/issuer1");

        using var provider = services.BuildServiceProvider();

        Assert.Equal(
            "https://localhost/issuer1",
            provider.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value.Issuer);
    }

    [Fact]
    public async Task Reject_A_Late_Http_Issuer_During_Host_Startup() {
        await using var factory = new WebAppFactory();
        await using var configured = factory.WithServices(services =>
            services.PostConfigure<SchemataAuthorizationOptions>(options => options.Issuer = "http://auth.example"));

        var error = Assert.Throws<InvalidOperationException>(() => {
            using var client = configured.CreateClient();
        });

        Assert.Contains("must be an absolute HTTPS URI", error.Message);
    }

    [Theory]
    [InlineData("https://Auth.Example:443/", "/.well-known/oauth-authorization-server", "https://Auth.Example:443/Connect/Token", "https://Auth.Example:443/.well-known/jwks")]
    [InlineData("https://Auth.Example:443/tenant", "/.well-known/oauth-authorization-server/tenant", "https://Auth.Example:443/tenant/Connect/Token", "https://Auth.Example:443/tenant/.well-known/jwks")]
    public async Task Publish_The_Late_Https_Issuer_And_Derived_Endpoint_Urls(
        string issuer,
        string discoveryPath,
        string tokenEndpoint,
        string jwksUri
    ) {
        await using var factory = new WebAppFactory();
        await using var configured = factory.WithServices(services =>
            services.PostConfigure<SchemataAuthorizationOptions>(options => options.Issuer = issuer));
        using var client = configured.CreateClient();

        using var metadata = JsonDocument.Parse(await client.GetStringAsync(discoveryPath));
        var root = metadata.RootElement;

        Assert.Equal(issuer, root.GetProperty("issuer").GetString());
        Assert.Equal(tokenEndpoint, root.GetProperty("token_endpoint").GetString());
        Assert.Equal(jwksUri, root.GetProperty("jwks_uri").GetString());
    }
}
