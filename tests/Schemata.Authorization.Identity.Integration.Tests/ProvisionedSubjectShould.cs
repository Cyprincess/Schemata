using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Identity.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Scim;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Schemata.Tests.AuthorizationScim;
using static Schemata.Tests.AuthorizationScim.ScimRequests;

namespace Schemata.Authorization.Identity.Integration.Tests;

[Trait("Layer", "Integration")]
public class ProvisionedSubjectShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scim_Deactivation_Blocks_Exchange_Of_An_Unused_Authorization_Code(bool delete) {
        const string redirectUri = "https://localhost/callback";
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        using var host = new AuthorizationScimHost<IdentityClaimsTestProgram>("Combined");
        using var scim = Client(host);
        using var oauth = Client(host);

        var user = await SendAsync(scim, HttpMethod.Post, "/scim/v2/Users", new {
            schemas = new[] { ScimConstants.UserSchema }, userName = "deactivation", active = true,
        });
        Assert.Equal(HttpStatusCode.Created, user.Status);
        var userId = user.Json().GetProperty("id").GetString()!;
        string subject;
        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(userId);
            Assert.NotNull(stored);
            Assert.True(stored.AdministrativelyActive);
            subject = Assert.IsType<string>(stored.CanonicalName);
        }
        oauth.DefaultRequestHeaders.Add("X-Test-Subject", subject);

        var body = ValidBody("Deactivation client", "deactivation-client");
        body[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Authorize", "e:/Connect/Token" } };
        var created = await SendAsync(scim, HttpMethod.Post, Applications, body, privileged: true);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var clientId = created.Json().GetProperty("clientId").GetString()!;

        async Task<string> AuthorizeAsync(string state) {
            using var authorize = await oauth.GetAsync($"/connect/authorize?client_id={Uri.EscapeDataString(clientId)}"
                + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&scope=openid&prompt=consent&state={state}"
                + $"&code_challenge={challenge}&code_challenge_method=S256");
            Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
            var location = Assert.IsAssignableFrom<Uri>(authorize.Headers.Location);
            Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));
            var interaction = HttpUtility.ParseQueryString(location.Query);
            using var approve = await oauth.PostAsync("/connect/interact", new FormUrlEncodedContent(new Dictionary<string, string> {
                ["code"] = Assert.IsType<string>(interaction["code"]),
                ["code_type"] = Assert.IsType<string>(interaction["code_type"]),
            }));
            Assert.Equal(HttpStatusCode.Found, approve.StatusCode);
            var callback = Assert.IsAssignableFrom<Uri>(approve.Headers.Location);
            Assert.Equal(redirectUri, callback.GetLeftPart(UriPartial.Path));
            var query = HttpUtility.ParseQueryString(callback.Query);
            Assert.Equal(state, query["state"]);
            Assert.Null(query["error"]);
            return Assert.IsType<string>(query["code"]);
        }

        Task<HttpResponseMessage> ExchangeAsync(string code) => oauth.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string> {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
                ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier,
            }));

        var acceptedCode = await AuthorizeAsync("active-control");
        var unusedCode = await AuthorizeAsync("deactivation");
        Assert.NotEqual(acceptedCode, unusedCode);

        using (var issued = await ExchangeAsync(acceptedCode)) {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await JsonAsync(issued)).GetProperty("access_token").GetString()));
        }
        Assert.Equal(1, await CountAccessTokensAsync());

        var userUri = $"/scim/v2/Users/{userId}";
        if (delete) {
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(scim, HttpMethod.Delete, userUri)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(scim, HttpMethod.Get, userUri)).Status);
        } else {
            var deactivated = await SendAsync(scim, HttpMethod.Patch, userUri, new {
                schemas = new[] { ScimConstants.PatchOpSchema },
                Operations = new[] { new { op = "replace", path = "active", value = false } },
            });
            Assert.Equal(HttpStatusCode.OK, deactivated.Status);
            Assert.False(deactivated.Json().GetProperty("active").GetBoolean());
        }

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await manager.FindByIdAsync(userId);
            if (delete) {
                Assert.Null(stored);
            } else {
                Assert.NotNull(stored);
                Assert.False(stored.AdministrativelyActive);
            }
        }

        var before = await CountAccessTokensAsync();
        using var denied = await ExchangeAsync(unusedCode);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var error = await JsonAsync(denied);
        Assert.Equal("invalid_grant", error.GetProperty("error").GetString());
        Assert.False(error.TryGetProperty("access_token", out _));
        Assert.False(error.TryGetProperty("refresh_token", out _));
        Assert.False(error.TryGetProperty("id_token", out _));
        Assert.Equal(before, await CountAccessTokensAsync());

        async Task<int> CountAccessTokensAsync() {
            using var scope = host.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
                .CountAsync(query => query.Where(token => token.Parent == subject && token.Type == TokenTypes.AccessToken));
        }
    }
}
