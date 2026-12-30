using System;
using Schemata.Authorization.Foundation;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public class CanonicalIssuerShould
{
    [Theory]
    [InlineData("https://localhost")]
    [InlineData("https://localhost/")]
    [InlineData("https://localhost/issuer1")]
    [InlineData("https://auth.example.com:8443/tenant/one")]
    public void Accept_Root_And_Path_Issuers_Verbatim(string issuer) {
        var uri = CanonicalIssuer.Validate(issuer);

        Assert.Equal(issuer, uri.OriginalString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-uri")]
    [InlineData("issuer1/path")]
    [InlineData("http://localhost")]
    [InlineData("https://user@localhost")]
    [InlineData("https://localhost/?x=1")]
    [InlineData("https://localhost/issuer1?x=1")]
    [InlineData("https://localhost#section")]
    [InlineData("https://localhost/issuer1#section")]
    [InlineData("https://localhost/issuer1/")]
    public void Reject_Non_Canonical_Issuers(string? issuer) {
        Assert.Throws<InvalidOperationException>(() => CanonicalIssuer.Validate(issuer));
    }

    [Theory]
    [InlineData("https://localhost",
                "/.well-known/openid-configuration",
                "/.well-known/oauth-authorization-server",
                "/.well-known/jwks")]
    [InlineData("https://localhost/",
                "/.well-known/openid-configuration",
                "/.well-known/oauth-authorization-server",
                "/.well-known/jwks")]
    [InlineData("https://localhost/issuer1",
                "/issuer1/.well-known/openid-configuration",
                "/.well-known/oauth-authorization-server/issuer1",
                "/issuer1/.well-known/jwks")]
    public void Derive_The_Well_Known_Routes_From_The_Issuer(
        string value,
        string openIdConfiguration,
        string oauthAuthorizationServer,
        string jwks
    ) {
        var issuer = CanonicalIssuer.Validate(value);

        Assert.Equal(openIdConfiguration, CanonicalIssuer.OpenIdConfiguration(issuer));
        Assert.Equal(oauthAuthorizationServer, CanonicalIssuer.OAuthAuthorizationServer(issuer));
        Assert.Equal(jwks, CanonicalIssuer.Jwks(issuer));
    }

    [Theory]
    [InlineData("https://localhost", "/Connect/Token", "https://localhost/Connect/Token")]
    [InlineData("https://localhost/", "/Connect/Token", "https://localhost/Connect/Token")]
    [InlineData("https://localhost/issuer1", "/Connect/Token", "https://localhost/issuer1/Connect/Token")]
    [InlineData("https://auth.example:443/", "/Connect/Token", "https://auth.example:443/Connect/Token")]
    [InlineData("HTTPS://Auth.Example:8443", "/Connect/Token", "HTTPS://Auth.Example:8443/Connect/Token")]
    [InlineData("https://auth.example.com:8443/tenant/one", "/.well-known/jwks", "https://auth.example.com:8443/tenant/one/.well-known/jwks")]
    [InlineData("https://[2001:0DB8::0001]:443/tenant/one", "/.well-known/jwks", "https://[2001:0DB8::0001]:443/tenant/one/.well-known/jwks")]
    public void Combine_Endpoint_Urls_Without_A_Double_Slash(string issuer, string endpoint, string expected) {
        Assert.Equal(expected, CanonicalIssuer.Combine(issuer, endpoint));
    }
}
