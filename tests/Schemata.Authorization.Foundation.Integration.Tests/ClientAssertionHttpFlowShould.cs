using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

/// <summary>
///     Issue #131 transferred #70 acceptance over real HTTP: registered
///     <c>private_key_jwt</c>/<c>client_secret_jwt</c> clients authenticate the client-credentials
///     grant through <c>client_assertion</c>, while an invalid signature, a client mismatch, and a
///     mixed assertion+secret presentation are rejected.
/// </summary>
public class ClientAssertionHttpFlowShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    private const string Issuer = "https://localhost";

    [Theory]
    [InlineData("Testing", "https://localhost/Connect/Token")]
    [InlineData("RootIssuerWithExplicitPort", "HTTPS://LocalHost:443/Connect/Token")]
    public async Task Private_Key_Jwt_Client_Completes_Client_Credentials_Over_Http(string environment, string audience) {
        using var host = factory.WithEnvironment(environment);
        using var rsa = RSA.Create(2048);
        var clientId = await SeedPrivateKeyJwtClientAsync(host, rsa, "pkjwt-client");

        using var client = host.CreateClient();
        using var request = Token(
            ("grant_type", GrantTypes.ClientCredentials),
            ("client_id", clientId),
            ("client_assertion_type", ClientAssertionTypes.JwtBearer),
            ("client_assertion", Mint(rsa, clientId, audience: audience)));
        using var response = await client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Private_Key_Jwt_Rejects_An_Unregistered_Signing_Key() {
        using var rsa = RSA.Create(2048);
        var clientId = await SeedPrivateKeyJwtClientAsync(factory, rsa, "pkjwt-forged-client");

        using var forged = RSA.Create(2048);
        var response = await factory.CreateClient().SendAsync(Token(
            ("grant_type", GrantTypes.ClientCredentials),
            ("client_id", clientId),
            ("client_assertion_type", ClientAssertionTypes.JwtBearer),
            ("client_assertion", Mint(forged, clientId))));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(OAuthErrors.InvalidClient,
            JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Private_Key_Jwt_Rejects_A_Foreign_Subject_With_Either_Issuer(bool registeredIssuer) {
        using var rsa = RSA.Create(2048);
        var clientId = await SeedPrivateKeyJwtClientAsync(factory, rsa, $"pkjwt-mismatch-client-{registeredIssuer}");
        using var client = factory.CreateClient();
        using var request = Token(
            ("grant_type", GrantTypes.ClientCredentials),
            ("client_id", clientId),
            ("client_assertion_type", ClientAssertionTypes.JwtBearer),
            ("client_assertion", Mint(rsa, "someone-else", registeredIssuer ? clientId : null)));
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(OAuthErrors.InvalidClient, body.RootElement.GetProperty("error").GetString());
        Assert.False(body.RootElement.TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task Assertion_Beside_A_Posted_Secret_Is_An_Assertion_Specific_Rejection() {
        using var rsa = RSA.Create(2048);
        var clientId = await SeedPrivateKeyJwtClientAsync(factory, rsa, "pkjwt-mixed-client");

        var response = await factory.CreateClient().SendAsync(Token(
            ("grant_type", GrantTypes.ClientCredentials),
            ("client_id", clientId),
            ("client_secret", "a-secret-any-secret"),
            ("client_assertion_type", ClientAssertionTypes.JwtBearer),
            ("client_assertion", Mint(rsa, clientId))));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(OAuthErrors.InvalidClient, body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task Client_Secret_Jwt_Client_Completes_Client_Credentials_Over_Http() {
        const string secret = "csjwt-shared-secret-0123456789abcdef0123456789";
        var clientId = await SeedClientSecretJwtClientAsync(secret);
        var key      = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));

        var response = await factory.CreateClient().SendAsync(Token(
            ("grant_type", GrantTypes.ClientCredentials),
            ("client_id", clientId),
            ("client_assertion_type", ClientAssertionTypes.JwtBearer),
            ("client_assertion", Mint(key, SigningAlgorithms.HmacSha256, clientId))));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        Assert.Equal(Schemes.Bearer, document.RootElement.GetProperty("token_type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("access_token").GetString()));
    }

    private static async Task<string> SeedPrivateKeyJwtClientAsync(WebAppFactory host, RSA rsa, string clientId) {
        return await SeedClientAsync(host, clientId, ClientAuthMethods.PrivateKeyJwt,
            new() {
                Kind   = Kinds.Jwks,
                Usage  = Usages.Authentication,
                Status = Statuses.Valid,
                Value  = Jwks(rsa),
            });
    }

    private async Task<string> SeedClientSecretJwtClientAsync(string secret) {
        return await SeedClientAsync(factory, "csjwt-client", ClientAuthMethods.ClientSecretJwt,
            new() {
                Kind   = Kinds.Secret,
                Usage  = Usages.Authentication,
                Status = Statuses.Valid,
                Value  = secret,
            });
    }

    private static async Task<string> SeedClientAsync(WebAppFactory host, string clientId, string method, SchemataSecurity key) {
        await using var scope = host.Services.CreateAsyncScope();
        var apps = scope.ServiceProvider.GetRequiredService<Skeleton.Managers.IApplicationManager<SchemataApplication>>();
        var app = new SchemataApplication {
            Name         = clientId,
            ClientId     = clientId,
            TokenEndpointAuthMethod = method,
            Permissions  = ["e:/Connect/Token"],
            GrantTypes   = [GrantTypes.ClientCredentials],
        };
        await apps.CreateAsync(app);

        var securities = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        key.Uid    = Guid.NewGuid();
        key.Parent = Foundation.Services.SecurityParents.Application(app);
        key.Key    = clientId;
        await securities.CreateAsync(key);

        return clientId;
    }

    private static string Mint(RSA rsa, string subject, string? issuer = null, string audience = Issuer + Endpoints.Token) {
        return Mint(new RsaSecurityKey(rsa) { KeyId = "integration-1" }, SigningAlgorithms.RsaSha256, subject, issuer, audience);
    }

    private static string Mint(
        SecurityKey key, string algorithm, string subject, string? issuer = null, string audience = Issuer + Endpoints.Token
    ) {
        var now = DateTimeOffset.UtcNow;
        var descriptor = new SecurityTokenDescriptor {
            Issuer  = issuer ?? subject,
            Claims  = new Dictionary<string, object> {
                ["sub"] = subject,
                ["aud"] = audience,
                ["jti"] = Guid.NewGuid().ToString(),
            },
            Expires            = now.AddMinutes(5).UtcDateTime,
            NotBefore          = now.AddMinutes(-1).UtcDateTime,
            IssuedAt           = now.AddMinutes(-1).UtcDateTime,
            SigningCredentials = new(key, algorithm),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static string Jwks(RSA rsa) {
        var parameters = rsa.ExportParameters(false);
        var jwk = new {
            kty = "RSA",
            kid = "integration-1",
            use = "sig",
            n   = Base64UrlEncoder.Encode(parameters.Modulus!),
            e   = Base64UrlEncoder.Encode(parameters.Exponent!),
        };
        return "{\"keys\":[" + JsonSerializer.Serialize(jwk) + "]}";
    }

    private static HttpRequestMessage Token(params (string Name, string Value)[] form) {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in form) {
            pairs.Add(new(name, value));
        }
        var content = new FormUrlEncodedContent(pairs);
        return new(HttpMethod.Post, "/connect/token") {
            Content = content,
        };
    }
}
