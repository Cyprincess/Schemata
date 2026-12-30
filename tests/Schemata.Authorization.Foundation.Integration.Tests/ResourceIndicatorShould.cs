using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class ResourceIndicatorShould
{
    private const string RedirectUri = "https://localhost/callback";
    private const string Challenge   = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    /// <summary>The RFC 7636 Appendix B verifier matching the challenge.</summary>
    private const string Verifier    = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    /// <summary>The RFC 8707 §2.1 Figure 2 grant pair.</summary>
    private const string Calendar  = "https://cal.example.com/";
    private const string Contacts  = "https://contacts.example.com/";
    private const string Foreign   = "https://foreign.example.com/";

    private const string Issuer = "https://localhost";

    [Fact]
    public async Task Exchange_With_The_Granted_Resource_Set_Succeeds() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(InteractionAuthenticationHandler.SchemeName);

        var code = await Approve(client, Calendar, Contacts);

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("code_verifier", Verifier),
            new("resource", Calendar),
            new("resource", Contacts),
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        Assert.True(token.TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task Exchange_With_A_Different_Resource_Set_Is_InvalidTarget() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [Calendar, Contacts], "openid offline_access");

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("resource", Calendar),
            new("resource", Foreign),
        }));

        await Assert_InvalidTarget(response);

        using var retry = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("resource", Calendar),
            new("resource", Contacts),
        }));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var token = await JsonDocument.ParseAsync(await retry.Content.ReadAsStreamAsync());
        Assert.False(string.IsNullOrWhiteSpace(token.RootElement.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Exchange_With_Resources_Mints_An_Audience_Array() {
        using var factory = New_Jwt_Factory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(InteractionAuthenticationHandler.SchemeName);

        var code = await Approve(client, Calendar, Contacts);

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("code_verifier", Verifier),
            new("resource", Calendar),
            new("resource", Contacts),
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var token   = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var accessToken = token.GetProperty("access_token").GetString();
        Assert.NotNull(accessToken);
        var payload = Payload(accessToken);
        Assert.True(payload.TryGetProperty(Claims.Audience, out var aud));
        Assert.Equal(JsonValueKind.Array, aud.ValueKind);
        Assert.Equal(new[] { Calendar, Contacts }, aud.EnumerateArray().Select(entry => entry.GetString()));
    }

    [Fact]
    public async Task Exchange_Without_Resources_Defaults_The_Audience_To_The_Issuer() {
        using var factory = New_Jwt_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [], "openid offline_access");

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var token   = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var accessToken = token.GetProperty("access_token").GetString();
        Assert.NotNull(accessToken);
        var payload = Payload(accessToken);
        Assert.True(payload.TryGetProperty(Claims.Audience, out var aud));
        Assert.Equal(JsonValueKind.String, aud.ValueKind);
        Assert.Equal(Issuer, aud.GetString());
    }

    [Fact]
    public async Task Id_Token_Audience_Remains_The_Client_With_Resources() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [Calendar, Contacts], "openid offline_access");

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("resource", Calendar),
            new("resource", Contacts),
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var pair    = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var idToken = pair.GetProperty("id_token").GetString();
        Assert.NotNull(idToken);
        var payload = Payload(idToken);
        Assert.True(payload.TryGetProperty(Claims.Audience, out var aud));
        Assert.Equal("code-client", aud.GetString());
    }

    [Fact]
    public async Task Introspection_Echoes_The_Audience_Array() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [Calendar, Contacts], "openid offline_access");
        var exchange = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("resource", Calendar),
            new("resource", Contacts),
        }));
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);

        var pair = JsonDocument.Parse(await exchange.Content.ReadAsStreamAsync()).RootElement;

        var accessToken = pair.GetProperty("access_token").GetString();
        Assert.NotNull(accessToken);
        var response = await client.PostAsync(
            "/connect/introspect",
            new FormUrlEncodedContent(new Dictionary<string, string> {
                ["token"]         = accessToken,
                ["client_id"]     = "introspect-client",
                ["client_secret"] = "introspect-secret",
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var introspection = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        Assert.True(introspection.GetProperty("active").GetBoolean());
        Assert.Equal(JsonValueKind.Array, introspection.GetProperty("aud").ValueKind);
        Assert.Equal(
            new[] { Calendar, Contacts },
            introspection.GetProperty("aud").EnumerateArray().Select(entry => entry.GetString()));
    }

    [Fact]
    public async Task Refresh_With_A_Subset_Of_The_Granted_Resources_Succeeds() {
        using var factory = New_Jwt_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [Calendar, Contacts], "openid offline_access");
        var exchange = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
        }));
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);

        var pair = JsonDocument.Parse(await exchange.Content.ReadAsStreamAsync()).RootElement;
        var refreshToken = pair.GetProperty("refresh_token").GetString();
        Assert.NotNull(refreshToken);

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.RefreshToken),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("refresh_token", refreshToken),
            new("resource", Contacts),
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var narrowed = Payload(token.GetProperty("access_token").GetString()!);
        Assert.Equal(Contacts, narrowed.GetProperty(Claims.Audience).GetString());
    }

    [Fact]
    public async Task Refresh_With_A_Foreign_Resource_Is_InvalidTarget() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient();

        var code = await Mint_Code(factory, [Calendar, Contacts], "openid offline_access");
        var exchange = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.AuthorizationCode),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("code", code),
            new("redirect_uri", RedirectUri),
        }));
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);

        var pair = JsonDocument.Parse(await exchange.Content.ReadAsStreamAsync()).RootElement;
        var refreshToken = pair.GetProperty("refresh_token").GetString();
        Assert.NotNull(refreshToken);

        var response = await client.SendAsync(Token(new() {
            new("grant_type", GrantTypes.RefreshToken),
            new("client_id", "code-client"),
            new("client_secret", "code-secret"),
            new("refresh_token", refreshToken),
            new("resource", Foreign),
        }));

        await Assert_InvalidTarget(response);
    }

    [Fact]
    public async Task Authorize_With_A_Fragment_Resource_Is_InvalidTarget() {
        using var factory = New_Authenticated_Factory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync("/connect/authorize?client_id=browser-client"
            + "&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
            + "&response_type=code&state=xyz"
            + "&code_challenge=" + Challenge
            + "&code_challenge_method=S256"
            + "&resource=" + Uri.EscapeDataString("https://cal.example.com/#row"));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location;
        Assert.NotNull(location);
        var query = HttpUtility.ParseQueryString(location.Query);
        Assert.Equal(OAuthErrors.InvalidTarget, query["error"]);
    }

    [Fact]
    public async Task Rotate_A_Narrowed_Access_Token_Without_Narrowing_The_Refresh_Grant() {
        using var factory = New_Jwt_Factory();
        using var client = factory.CreateClient();
        const string originalScope = "openid offline_access";
        var code = await Mint_Code(factory, [], originalScope);
        using var initial = await RedeemCode(client, code);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        using var original = await JsonDocument.ParseAsync(await initial.Content.ReadAsStreamAsync());
        var firstRefresh = original.RootElement.GetProperty(Parameters.RefreshToken).GetString()!;

        using var narrow = await Refresh(client, firstRefresh, Scopes.OfflineAccess);
        Assert.Equal(HttpStatusCode.OK, narrow.StatusCode);
        using var narrowed = await JsonDocument.ParseAsync(await narrow.Content.ReadAsStreamAsync());
        Assert.Equal(Scopes.OfflineAccess, narrowed.RootElement.GetProperty(Parameters.Scope).GetString());
        Assert.Equal(Scopes.OfflineAccess, Payload(narrowed.RootElement.GetProperty(Parameters.AccessToken).GetString()!)
            .GetProperty(Claims.Scope).GetString());
        Assert.False(narrowed.RootElement.TryGetProperty(Parameters.IdToken, out _));
        var replacement = narrowed.RootElement.GetProperty(Parameters.RefreshToken).GetString()!;
        Assert.NotEqual(firstRefresh, replacement);

        await using (var scope = factory.Services.CreateAsyncScope()) {
            var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
            var predecessor = (await tokens.FindByReferenceIdAsync(firstRefresh))!;
            var retained = (await tokens.FindByReferenceIdAsync(replacement))!;
            var scoped = (await tokens.FindByReferenceIdAsync(narrowed.RootElement.GetProperty(Parameters.AccessToken).GetString()))!;
            Assert.Equal(TokenStatuses.Redeemed, predecessor.Status);
            Assert.Equal(TokenStatuses.Valid, retained.Status);
            Assert.False(string.IsNullOrWhiteSpace(retained.Family));
            Assert.Equal(predecessor.Family, retained.Family);
            Assert.Equal(retained.Family, scoped.Family);
            var ceiling = JsonSerializer.Deserialize<AuthorizationGrantContext>(retained.GrantContext!, Schemata.Common.SchemataJson.Default)!;
            var accessGrant = JsonSerializer.Deserialize<AuthorizationGrantContext>(scoped.GrantContext!, Schemata.Common.SchemataJson.Default)!;
            Assert.Equal(originalScope, ceiling.Scope);
            Assert.Equal(GrantProfiles.OpenIdConnect, ceiling.Profile);
            Assert.Equal(Scopes.OfflineAccess, accessGrant.Scope);
            Assert.Equal(GrantProfiles.OAuth, accessGrant.Profile);
        }

        using var expanded = await Refresh(client, replacement, originalScope + " profile");
        Assert.Equal(HttpStatusCode.BadRequest, expanded.StatusCode);
        using var error = await JsonDocument.ParseAsync(await expanded.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidScope, error.RootElement.GetProperty(Parameters.Error).GetString());

        using var restored = await Refresh(client, replacement, originalScope);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var renewed = await JsonDocument.ParseAsync(await restored.Content.ReadAsStreamAsync());
        Assert.Equal(originalScope, renewed.RootElement.GetProperty(Parameters.Scope).GetString());
        Assert.Equal(originalScope, Payload(renewed.RootElement.GetProperty(Parameters.AccessToken).GetString()!)
            .GetProperty(Claims.Scope).GetString());
        Assert.False(string.IsNullOrWhiteSpace(renewed.RootElement.GetProperty(Parameters.IdToken).GetString()));
    }

    [Theory]
    [InlineData("CodeOnly", true)]
    [InlineData("Authenticated", false)]
    public async Task Omit_Refresh_Token_When_The_Host_Or_Client_Cannot_Redeem_It(
        string environment, bool clientPermitsRefresh
    ) {
        using var factory = new WebAppFactory().WithEnvironment(environment);
        using var client = factory.CreateClient();
        if (!clientPermitsRefresh) {
            await using var scope = factory.Services.CreateAsyncScope();
            var applications = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var app = (await applications.FindByClientIdAsync("code-client"))!;
            app.GrantTypes = [GrantTypes.AuthorizationCode];
            await applications.UpdateAsync(app);
        }

        var code = await Mint_Code(factory, [], "openid offline_access");
        using var response = await RedeemCode(client, code);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var token = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.False(string.IsNullOrWhiteSpace(token.RootElement.GetProperty(Parameters.AccessToken).GetString()));
        Assert.False(token.RootElement.TryGetProperty(Parameters.RefreshToken, out _));
    }

    private static Task<HttpResponseMessage> RedeemCode(HttpClient client, string code) => client.SendAsync(Token([
        new(Parameters.GrantType, GrantTypes.AuthorizationCode),
        new(Parameters.ClientId, "code-client"),
        new(Parameters.ClientSecret, "code-secret"),
        new(Parameters.Code, code),
        new(Parameters.RedirectUri, RedirectUri),
    ]));

    private static Task<HttpResponseMessage> Refresh(HttpClient client, string refresh, string scope) => client.SendAsync(Token([
        new(Parameters.GrantType, GrantTypes.RefreshToken),
        new(Parameters.ClientId, "code-client"),
        new(Parameters.ClientSecret, "code-secret"),
        new(Parameters.RefreshToken, refresh),
        new(Parameters.Scope, scope),
    ]));

    private static async Task Assert_InvalidTarget(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        Assert.Equal(OAuthErrors.InvalidTarget, error.GetProperty("error").GetString());
    }

    /// <summary>
    ///     Runs the interactive legs: authorize with the given resources, approve at the
    ///     interaction endpoint, and return the authorization code from the callback.
    /// </summary>
    private static async Task<string> Approve(HttpClient client, params string[] resources) {
        var url = "/connect/authorize?client_id=code-client"
                + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                + "&response_type=code&state=xyz"
                + "&code_challenge=" + Challenge
                + "&code_challenge_method=S256";
        foreach (var resource in resources) {
            url += "&resource=" + Uri.EscapeDataString(resource);
        }

        var authorize = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);

        var location = authorize.Headers.Location;
        Assert.NotNull(location);
        var interaction = HttpUtility.ParseQueryString(location.Query);
        var code     = interaction[Parameters.Code];
        var codeType = interaction[Parameters.CodeType];
        Assert.NotNull(code);
        Assert.NotNull(codeType);
        var approve = await client.PostAsync(
            "/connect/interact",
            new FormUrlEncodedContent(new Dictionary<string, string> {
                ["code"]      = code,
                ["code_type"] = codeType,
            }));
        var approveBody = await approve.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Found == approve.StatusCode, approveBody);

        var callbackLocation = approve.Headers.Location;
        Assert.NotNull(callbackLocation);
        var callback = HttpUtility.ParseQueryString(callbackLocation.Query);
        var callbackCode = callback[Parameters.Code];
        Assert.NotNull(callbackCode);
        return callbackCode;
    }

    /// <summary>
    ///     Issues a code through the sign-in service the way the interaction approval path does,
    ///     so the payload reconstruction carries the granted resources.
    /// </summary>
    private static async Task<string> Mint_Code(WebAppFactory factory, string[] resources, string scopes) {
        using var scope  = factory.Services.CreateScope();
        var       signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new List<Claim> {
                new(IdentityClaims.Subject, "users/u-1"),
                new(Claims.ClientId, "code-client"),
            }, "test"));

        var properties = new Dictionary<string, string?> {
            [Properties.GrantType]    = GrantTypes.AuthorizationCode,
            [Properties.ResponseType] = ResponseTypes.Code,
            [Properties.Scope]        = scopes,
            [Properties.RedirectUri]  = RedirectUri,
            [Properties.ResponseMode] = ResponseModes.Query,
        };
        properties[Properties.GrantProfile] = GrantProfiles.OpenIdConnect;
        if (resources.Length > 0) {
            properties[Properties.Resources] = string.Join(" ", resources);
        }

        var response = await signIn.IssueAsync(principal, properties, AuthorizationSignInResponseKind.Callback);
        Assert.NotNull(response.Callback);
        var mintedCode = response.Callback.Parameters[Parameters.Code];
        Assert.NotNull(mintedCode);
        return mintedCode;
    }

    private static HttpRequestMessage Token(List<KeyValuePair<string, string>> fields) {
        return new(HttpMethod.Post, "/connect/token") { Content = new FormUrlEncodedContent(fields) };
    }

    /// <summary>Decodes a JWT payload segment into its raw JSON so scalar and array shapes are visible.</summary>
    private static JsonElement Payload(string jwt) {
        using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.Split('.')[1]));
        return document.RootElement.Clone();
    }

    private static WebAppFactory New_Authenticated_Factory() {
        return new WebAppFactory()
            .WithEnvironment("Authenticated")
            .WithServices(Configure_Interaction_Authentication);
    }

    /// <summary>A factory issuing plain signed JWT access tokens so tests can parse their payloads.</summary>
    private static WebAppFactory New_Jwt_Factory() {
        return new WebAppFactory().WithEnvironment("Authenticated").WithServices(services => {
            Configure_Interaction_Authentication(services);
            services.PostConfigure<SchemataAuthorizationOptions>(o => o.AccessTokenFormat = TokenFormats.Jwt);
        });
    }

    private static void Configure_Interaction_Authentication(IServiceCollection services) {
        services.AddAuthentication(InteractionAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, InteractionAuthenticationHandler>(
                    InteractionAuthenticationHandler.SchemeName, _ => { });
    }

    /// <summary>Authenticates the resource owner for the interaction approval POST.</summary>
    private sealed class InteractionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory                               logger,
        UrlEncoder                                   encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ManagementTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Request.Headers.Authorization != SchemeName) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new(IdentityClaims.Subject, "users/u-1"),
            ], SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new(principal, SchemeName)));
        }
    }
}
