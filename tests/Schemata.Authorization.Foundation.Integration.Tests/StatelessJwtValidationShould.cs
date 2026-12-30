using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class StatelessJwtValidationShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    private const string CanonicalSubject = "users/u-1";
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue_Grant_Metadata_Only_In_The_Opted_In_Signed_Access_Jwt(bool stateless) {
        using var host = factory.WithEnvironment(stateless ? "StatelessJwt" : "Testing").WithServices(services =>
            services.Configure<SchemataAuthorizationOptions>(options => options.AccessTokenFormat = TokenFormats.Jwt));
        using var client = host.CreateClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            [Parameters.GrantType] = GrantTypes.ClientCredentials,
            [Parameters.ClientId] = "test-client",
            [Parameters.ClientSecret] = "test-secret",
        });
        using var response = await client.PostAsync(Endpoints.Token, form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var jwt = new JsonWebToken(document.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(TokenMediaTypes.AccessToken, jwt.Typ);

        if (stateless) {
            Assert.Equal(GrantSubjectKinds.Application, jwt.GetClaim(Claims.GrantSubjectKind).Value);
            Assert.Equal(GrantProfiles.OAuth, jwt.GetClaim(Claims.GrantProfile).Value);
        } else {
            Assert.DoesNotContain(jwt.Claims, claim => claim.Type is Claims.GrantSubjectKind or Claims.GrantProfile or Claims.PairwiseSubject);
        }
    }

    [Fact]
    public async Task Authenticate_Unstored_Pairwise_Jwt_With_The_Internal_Subject() {
        var observer = new ObserveUserInfoSubject();
        using var host = factory.WithEnvironment("StatelessJwt").WithServices(services => {
            services.Configure<SchemataAuthorizationOptions>(options => options.PairwiseSalt = "isolated-test-sector-salt");
            services.AddSingleton<IUserInfoAdvisor>(observer);
        });
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var apps = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var app = (await apps.FindByClientIdAsync("test-client"))!;
        app.SubjectType = SubjectTypes.Pairwise;
        app.SectorIdentifierUri = "https://rp.example/sector";
        await apps.UpdateAsync(app);
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new(Claims.ClientId, "test-client")], "test"));
        var wire = (await services.GetRequiredService<IPairwiseSubjectTranslator>().ToPairwiseAsync(CanonicalSubject, principal))!;
        var issuer = services.GetRequiredService<TokenService<SchemataSecurity>>();
        var now = DateTimeOffset.UtcNow;
        await using var signing = await issuer.BeginSigningAsync();
        var token = SchemataAuthenticationHandler<SchemataApplication, SchemataSecurity, SchemataToken>.PrepareToken(
            issuer, signing, [new(IdentityClaims.Subject, wire), new(Claims.ClientId, "test-client"),
                new(Claims.Audience, "https://localhost"), new(Claims.Scope, "openid profile")], TokenFormats.Jwt,
            now, now.AddMinutes(5), TokenTypes.AccessToken, CanonicalSubject, app.CanonicalName, null, null,
            new() { SubjectKind = GrantSubjectKinds.EndUser, Profile = GrantProfiles.OpenIdConnect });
        var presented = token.ReferenceId!;
        Assert.NotEqual(CanonicalSubject, new JsonWebToken(presented).Subject);
        Assert.DoesNotContain(CanonicalSubject, Base64UrlEncoder.Decode(new JsonWebToken(presented).EncodedPayload));

        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
        request.Headers.Authorization = new(Schemes.Bearer, presented);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var profile = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(wire, profile.RootElement.GetProperty(IdentityClaims.Subject).GetString());
        Assert.Equal(CanonicalSubject, observer.InternalSubject);
    }

    [Theory]
    [InlineData("valid", HttpStatusCode.OK)]
    [InlineData("unsigned", HttpStatusCode.Unauthorized)]
    [InlineData("tampered", HttpStatusCode.Unauthorized)]
    [InlineData("issuer", HttpStatusCode.Unauthorized)]
    [InlineData("audience", HttpStatusCode.Unauthorized)]
    [InlineData("expiry", HttpStatusCode.Unauthorized)]
    [InlineData("typ", HttpStatusCode.Unauthorized)]
    [InlineData("encrypted", HttpStatusCode.Unauthorized)]
    [InlineData("reference", HttpStatusCode.Unauthorized)]
    [InlineData("missing-subject", HttpStatusCode.Unauthorized)]
    [InlineData("missing-client", HttpStatusCode.Unauthorized)]
    [InlineData("malformed-cnf", HttpStatusCode.Unauthorized)]
    public async Task Enforce_Signed_Access_Jwt_Profile(string variant, HttpStatusCode expected) {
        using var host = factory.WithEnvironment("StatelessJwt");
        using var scope = host.Services.CreateScope();
        var issuer = scope.ServiceProvider.GetRequiredService<TokenService<SchemataSecurity>>();
        await using var signing = await issuer.BeginSigningAsync();
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> {
            [IdentityClaims.Subject] = "users/u-1",
            [Claims.ClientId] = "test-client",
            [Claims.Audience] = variant == "audience" ? "https://elsewhere.example" : "https://localhost",
            [Claims.Scope] = "openid profile",
            [Claims.GrantSubjectKind] = GrantSubjectKinds.EndUser,
            [Claims.JwtId] = Guid.NewGuid().ToString("N"),
        };
        if (variant == "missing-subject") claims.Remove(IdentityClaims.Subject);
        if (variant == "missing-client") claims.Remove(Claims.ClientId);
        if (variant == "malformed-cnf") claims[Claims.Cnf] = "not-an-object";
        var value = variant == "reference" ? issuer.CreateReference() : new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            Issuer = variant == "issuer" ? "https://elsewhere.example" : "https://localhost",
            TokenType = variant == "typ" ? "JWT" : TokenMediaTypes.AccessToken,
            Claims = claims,
            SigningCredentials = variant == "unsigned" ? null : signing.Primary,
            EncryptingCredentials = variant == "encrypted" ? signing.Encrypting : null,
            IssuedAt = now.AddMinutes(-5),
            NotBefore = now.AddMinutes(-5),
            Expires = variant == "expiry" ? now.AddSeconds(-10) : now.AddMinutes(5),
        });
        if (variant == "tampered") {
            var position = value.LastIndexOf('.') + 1;
            value = value[..position] + (value[position] == 'A' ? 'B' : 'A') + value[(position + 1)..];
        }
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
        request.Headers.Authorization = new(Schemes.Bearer, value);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    private sealed class ObserveUserInfoSubject : IUserInfoAdvisor
    {
        public int Order => 0;

        public string? InternalSubject { get; private set; }

        public Task<AdviseResult> AdviseAsync(AdviceContext context, UserInfoContext userInfo, CancellationToken ct) {
            InternalSubject = userInfo.InternalSubject;
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
