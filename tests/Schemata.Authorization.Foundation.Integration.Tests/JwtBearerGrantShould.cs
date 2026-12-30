using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class JwtBearerGrantShould
{
    private const string Issuer   = "https://localhost";
    private const string Identity = "https://jwt-idp.example.com";
    private const string Subject = "users/u-1";

    private static readonly DateTimeOffset Anchor = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Exchange_A_Trusted_Assertion_For_An_Access_Token_For_Its_Subject() {
        using var rsa = RSA.Create(2048);
        using var factory = New_Factory(rsa);
        var client = factory.CreateClient();

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.JwtBearer),
            new("assertion", Mint(rsa)),
            new("client_id", "jwt-client"),
            new("client_secret", "jwt-secret"),
            new("scope", "api:read"),
        }));
        Assert.True(HttpStatusCode.OK == response.StatusCode,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

        var pair    = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var payload = Payload(pair.GetProperty("access_token").GetString()!);
        Assert.Equal(Subject, payload.GetProperty("sub").GetString());
        Assert.Equal("jwt-client", payload.GetProperty("client_id").GetString());
        Assert.Equal(Issuer, payload.GetProperty("aud").GetString());

        // RFC 7521 §4.1: assertion grants yield short-lived access tokens, not refresh tokens.
        Assert.False(pair.TryGetProperty("refresh_token", out _));
    }

    [Fact]
    public async Task Reject_An_Assertion_From_An_Untrusted_Issuer_With_InvalidGrant() {
        using var rsa = RSA.Create(2048);
        using var factory = new WebAppFactory().WithServices(
            services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(Anchor)));
        var client = factory.CreateClient();

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.JwtBearer),
            new("assertion", Mint(rsa)),
            new("client_id", "jwt-client"),
            new("client_secret", "jwt-secret"),
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        Assert.Equal(OAuthErrors.InvalidGrant, error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Discovery_Advertises_The_Jwt_Bearer_Grant() {
        using var rsa = RSA.Create(2048);
        using var factory = New_Factory(rsa);
        var client = factory.CreateClient();

        var response = await client.GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json   = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var grants = json.RootElement.GetProperty("grant_types_supported");
        Assert.Contains(grants.EnumerateArray(), grant => grant.GetString() == GrantTypes.JwtBearer);
    }

    [Fact]
    public async Task Machine_Assertion_Skips_EndUser_Admission_While_EndUser_Sub_Runs_It() {
        using var rsa = RSA.Create(2048);
        var subjects = new InactiveSubjectProvider();
        using var factory = New_Factory(rsa).WithServices(services => {
            services.AddSingleton<ISubjectProvider>(subjects);
        });
        var client = factory.CreateClient();

        var machine = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.JwtBearer),
            new("assertion", MintForSubject(rsa, "jwt-client")),
            new("client_id", "jwt-client"),
            new("client_secret", "jwt-secret"),
            new("scope", "api:read"),
        }));
        Assert.Equal(HttpStatusCode.OK, machine.StatusCode);
        Assert.Equal(0, subjects.Validations);

        var user = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.JwtBearer),
            new("assertion", MintForSubject(rsa, "users/inactive")),
            new("client_id", "jwt-client"),
            new("client_secret", "jwt-secret"),
            new("scope", "api:read"),
        }));
        Assert.Equal(HttpStatusCode.BadRequest, user.StatusCode);
        Assert.Equal(1, subjects.Validations);
        var error = JsonDocument.Parse(await user.Content.ReadAsStreamAsync()).RootElement;
        Assert.Equal(OAuthErrors.InvalidGrant, error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Custom_Grant_Subject_Classifier_Overrides_Default_Classification() {
        using var rsa = RSA.Create(2048);
        var subjects = new InactiveSubjectProvider();
        using var factory = New_Factory(rsa).WithServices(services => {
            services.AddSingleton<ISubjectProvider>(subjects);
            services.AddSingleton<IGrantSubjectClassifier>(new OverrideClassifier(GrantSubjectKinds.Application));
        });
        var client = factory.CreateClient();

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.JwtBearer),
            new("assertion", MintForSubject(rsa, "users/inactive")),
            new("client_id", "jwt-client"),
            new("client_secret", "jwt-secret"),
            new("scope", "api:read"),
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, subjects.Validations);
    }

    private static WebAppFactory New_Factory(RSA trustedKey) {
        return new WebAppFactory().WithServices(services => {
            services.PostConfigure<SchemataAuthorizationOptions>(o => {
                o.AccessTokenFormat = TokenFormats.Jwt;
                o.AddJwtBearerTrustedIssuer(Identity, new RsaSecurityKey(trustedKey));
            });
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(Anchor));
        });
    }

    private static HttpRequestMessage Token(List<KeyValuePair<string, string>> fields) {
        return new(HttpMethod.Post, "/connect/token") { Content = new FormUrlEncodedContent(fields) };
    }

    private static string Mint(RSA key) {
        var descriptor = new SecurityTokenDescriptor {
            Issuer = Identity,
            Claims = new Dictionary<string, object> {
                ["sub"] = Subject,
                ["aud"] = new[] { Issuer },
                ["jti"] = Guid.NewGuid().ToString("n"),
            },
            Expires            = Anchor.AddMinutes(5).UtcDateTime,
            NotBefore          = Anchor.AddMinutes(-1).UtcDateTime,
            IssuedAt           = Anchor.AddMinutes(-1).UtcDateTime,
            SigningCredentials = new(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <summary>Decodes a JWT payload segment into its raw JSON so scalar and array shapes are visible.</summary>
    private static JsonElement Payload(string jwt) {
        using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.Split('.')[1]));
        return document.RootElement.Clone();
    }

    private static string MintForSubject(RSA key, string subject) {
        var descriptor = new SecurityTokenDescriptor {
            Issuer = Identity,
            Claims = new Dictionary<string, object> {
                ["sub"] = subject,
                ["aud"] = new[] { Issuer },
                ["jti"] = Guid.NewGuid().ToString("n"),
            },
            Expires            = Anchor.AddMinutes(5).UtcDateTime,
            NotBefore          = Anchor.AddMinutes(-1).UtcDateTime,
            IssuedAt           = Anchor.AddMinutes(-1).UtcDateTime,
            SigningCredentials = new(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private sealed class InactiveSubjectProvider : ISubjectProvider
    {
        public int Validations { get; private set; }

        public Task<IEnumerable<Claim>> GetClaimsAsync(string subject, CancellationToken ct = default) {
            return Task.FromResult(Enumerable.Empty<Claim>());
        }

        public Task<bool> ValidateAsync(string subject, CancellationToken ct = default) {
            Validations++;
            return Task.FromResult(false);
        }
    }

    private sealed class OverrideClassifier(string kind) : IGrantSubjectClassifier
    {
        public string? Classify(string grantType, string? subject, string? clientId, ClaimsPrincipal? principal = null) {
            return kind;
        }
    }
}
