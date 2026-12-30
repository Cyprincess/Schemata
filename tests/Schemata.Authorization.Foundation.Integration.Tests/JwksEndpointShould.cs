using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public sealed class JwksEndpointShould
{
    [Fact]
    public async Task Returns_Both_Public_Uses_In_A_Json_Web_Key_Set() {
        await using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/.well-known/jwks");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TimeSpan.FromMinutes(5), response.Headers.CacheControl?.MaxAge);
        Assert.True(response.Headers.CacheControl?.MustRevalidate);

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var keys = json.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.Equal([("issuer-encryption", "enc"), ("issuer-signing", "sig")], keys
            .Select(key => (key.GetProperty("kid").GetString(), key.GetProperty("use").GetString()))
            .OrderBy(key => key.Item1, StringComparer.Ordinal));
        Assert.All(keys, key => {
            Assert.Equal(["alg", "e", "kid", "kty", "n", "use"], key.EnumerateObject()
                .Select(member => member.Name).Order(StringComparer.Ordinal));
            Assert.Equal("RSA", key.GetProperty("kty").GetString());
            Assert.Equal(key.GetProperty("use").GetString() == "sig" ? "RS256" : "RSA-OAEP",
                key.GetProperty("alg").GetString());
            Assert.False(string.IsNullOrWhiteSpace(key.GetProperty("n").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(key.GetProperty("e").GetString()));
        });
    }

    [Fact]
    public async Task Publishes_A_Singleton_Set_Member_Without_Unspecified_Key_Metadata() {
        await using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var modulus = Base64UrlEncoder.Encode(parameters.Modulus!);
        var exponent = Base64UrlEncoder.Encode(parameters.Exponent!);
        await store.CreateAsync(new() {
            Name = "verification-set",
            Parent = SecurityParents.Issuer("https://localhost"),
            Kid = "set-row-id",
            Kind = SecurityConstants.Kinds.Jwks,
            Usage = SecurityConstants.Usages.Signing,
            Status = SecurityConstants.Statuses.Valid,
            Value = $$"""{"keys":[{"kty":"RSA","n":"{{modulus}}","e":"{{exponent}}"}]}""",
        });

        using var document = JsonDocument.Parse(await client.GetStringAsync("/.well-known/jwks"));
        var key = Assert.Single(document.RootElement.GetProperty("keys").EnumerateArray(),
            entry => entry.GetProperty("n").GetString() == modulus);
        Assert.Equal(["e", "kty", "n", "use"], key.EnumerateObject()
            .Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal("RSA", key.GetProperty("kty").GetString());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.Equal(exponent, key.GetProperty("e").GetString());
    }

    [Theory]
    [InlineData(90)]
    [InlineData(0)]
    public async Task Caps_Cached_Jwks_Freshness_At_The_Encryption_Retention_Window(int retentionSeconds) {
        await using var factory = new WebAppFactory(configure: services =>
            services.Configure<SchemataSecurityOptions>(o => o.RetiredKeyRetention = TimeSpan.FromSeconds(retentionSeconds)));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/.well-known/jwks");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(retentionSeconds), response.Headers.CacheControl?.MaxAge);
    }
}
