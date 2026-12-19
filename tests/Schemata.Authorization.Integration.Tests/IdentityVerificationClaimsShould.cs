#nullable enable

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Identity.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class IdentityVerificationClaimsShould
{
    private const string ClientId = "identity-wire-client";
    private const string Username = "alice";
    private const string Password = "Valid-User-Password-123!";

    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, true)]
    public async Task Identity_Facts_Are_Booleans_Only_When_Granted(bool email, bool phone, bool entitled, bool signed) {
        using var host = new WebAppFactory().WithEnvironment("IdentityClaims");
        using var client = host.CreateClient();
        var subject = await SeedAsync(host, email, phone, signed);
        using var scope = host.Services.CreateScope();
        var signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new("sub", subject), new(Claims.ClientId, ClientId),
        ], "identity-test"));
        var issued = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.AuthorizationCode,
            [Properties.Scope] = entitled ? "openid email phone" : "openid",
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
        }, AuthorizationSignInResponseKind.Token);
        var token = Assert.IsType<TokenResponse>(issued.Token);
        Assert.NotNull(token.IdToken);
        using var payload = ReadJwtPayload(token.IdToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
        request.Headers.Authorization = new("Bearer", token.AccessToken);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var userInfo = signed ? ReadJwtPayload(body) : JsonDocument.Parse(body);

        foreach (var document in new[] { payload.RootElement, userInfo.RootElement }) {
            Assert.Equal(subject, document.GetProperty("sub").GetString());
            Assert.Equal(entitled, document.TryGetProperty(Claims.EmailVerified, out var emailVerified));
            Assert.Equal(entitled, document.TryGetProperty(Claims.PhoneNumberVerified, out var phoneVerified));
            if (entitled) {
                Assert.Equal(email ? JsonValueKind.True : JsonValueKind.False, emailVerified.ValueKind);
                Assert.Equal(phone ? JsonValueKind.True : JsonValueKind.False, phoneVerified.ValueKind);
            }
        }
    }

    [Fact]
    public async Task Opted_In_Password_Grant_Uses_Real_Identity_Password_Verification() {
        using var host = new WebAppFactory().WithEnvironment("IdentityClaims");
        using var client = host.CreateClient();
        await SeedAsync(host, email: true, phone: true);

        using var rejected = await PostPasswordAsync(client, "Wrong-Password-123!");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.InvalidGrant, error.GetProperty("error").GetString());

        using var accepted = await PostPasswordAsync(client, Password);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var token = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("api", token.GetProperty("scope").GetString());
        Assert.Equal(JsonValueKind.String, token.GetProperty("access_token").ValueKind);
        Assert.False(token.TryGetProperty("id_token", out _));
        Assert.False(accepted.Headers.Contains("Set-Cookie"));
    }

    private static Task<HttpResponseMessage> PostPasswordAsync(HttpClient client, string password) {
        return client.PostAsync(Endpoints.Token, new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = GrantTypes.Password, ["client_id"] = ClientId,
            ["username"] = Username, ["password"] = password, ["scope"] = "api",
        }));
    }

    private static JsonDocument ReadJwtPayload(string token) =>
        JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(new JsonWebToken(token).EncodedPayload));

    private static async Task<string> SeedAsync(WebAppFactory host, bool email, bool phone, bool signed = false) {
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
        var user = new SchemataUser {
            Name = Username, UserName = Username, Email = "alice@example.com", EmailConfirmed = email,
            PhoneNumber = "+15550101234", PhoneNumberConfirmed = phone,
        };
        var created = await users.CreateAsync(user, Password);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors));
        var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        await apps.CreateAsync(new() {
            Name = ClientId, ClientId = ClientId, ApplicationType = ApplicationTypes.Native,
            TokenEndpointAuthMethod = ClientAuthMethods.None, Permissions = ["e:/Connect/Token"],
            GrantTypes = [GrantTypes.AuthorizationCode, GrantTypes.Password], Scope = "openid email phone api",
            UserinfoSignedResponseAlg = signed ? SigningAlgorithms.RsaSha256 : null,
        });
        return "users/" + Username;
    }
}
