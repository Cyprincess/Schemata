using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class HistoricalBrowserFlowShould
{
    private const string RedirectUri = "https://rp.example/cb";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    [Theory]
    [InlineData("id_token", false, true, false)]
    [InlineData("token", false, false, true)]
    [InlineData("id_token token", false, true, true)]
    [InlineData("code id_token", true, true, false)]
    [InlineData("code token", true, false, true)]
    [InlineData("code id_token token", true, true, true)]
    [InlineData("none", false, false, false)]
    public async Task Public_Registration_And_Authorization_Use_The_Same_Response_Combinations(
        string responseType, bool code, bool id, bool access
    ) {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        using var discovery = await JsonDocument.ParseAsync(await client.GetStreamAsync("/.well-known/openid-configuration"));
        Assert.Contains(responseType, Values(discovery.RootElement, "response_types_supported"));

        string[] grants = code ? [GrantTypes.AuthorizationCode, GrantTypes.Implicit] : responseType == "none" ? [] : [GrantTypes.Implicit];
        var oauthOnly = responseType == ResponseTypes.Token;
        using var register = new HttpRequestMessage(HttpMethod.Post, Endpoints.Register) {
            Content = JsonContent.Create(new {
                redirect_uris = new[] { RedirectUri },
                response_types = new[] { responseType },
                grant_types = grants,
                scope = oauthOnly ? "api" : Scopes.OpenId,
                token_endpoint_auth_method = ClientAuthMethods.None,
            }),
        };
        register.Headers.Authorization = new("Bearer", "initial-token");
        using var registered = await client.SendAsync(register);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var registration = await registered.Content.ReadFromJsonAsync<JsonElement>();
        var clientId = registration.GetProperty("client_id").GetString()!;
        Assert.Equal(responseType, Assert.Single(Values(registration, "response_types")));
        Assert.Equal(grants, Values(registration, "grant_types"));

        using var scope = host.Services.CreateScope();
        var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var app = await apps.FindByClientIdAsync(clientId);
        Assert.NotNull(app);
        app.Permissions = ["e:/Connect/Authorize"];
        await apps.UpdateAsync(app);

        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
        var none = responseType == ResponseTypes.None;
        var url = AuthorizeUrl(clientId, responseType, pkce: code, oauthOnly: oauthOnly);
        using var callback = await ApproveAsync(client, url, none ? ResponseModes.Query : ResponseModes.Fragment);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = callback.Headers.Location!;
        Assert.Equal(RedirectUri, location.GetLeftPart(UriPartial.Path));
        var values = HttpUtility.ParseQueryString(none ? location.Query : location.Fragment.TrimStart('#'));
        Assert.Equal("s-1", values[Parameters.State]);
        Assert.Null(values[Parameters.Error]);
        Assert.Equal(code, values[Parameters.Code] is not null);
        Assert.Equal(id, values[Parameters.IdToken] is not null);
        Assert.Equal(access, values[Parameters.AccessToken] is not null);
        if (access) {
            using var verify = host.Services.CreateScope();
            var stored = await verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>()
                .FindByReferenceIdAsync(values[Parameters.AccessToken]);
            Assert.NotNull(stored);
            var grant = JsonSerializer.Deserialize<AuthorizationGrantContext>(stored.GrantContext!, Schemata.Common.SchemataJson.Default);
            Assert.Equal(code ? GrantTypes.AuthorizationCode : GrantTypes.Implicit, grant!.Source);
        }
    }

    [Theory]
    [InlineData(false, "code id_token")]
    [InlineData(true, "code id_token")]
    [InlineData(true, "code none")]
    public async Task Registration_Rejects_Disabled_Or_Incoherent_Response_Types(bool historical, string responseType) {
        using var host = historical ? new WebAppFactory().WithHistoricalFlows() : new WebAppFactory();
        using var client = host.CreateClient();
        using var register = new HttpRequestMessage(HttpMethod.Post, Endpoints.Register) {
            Content = JsonContent.Create(new {
                redirect_uris = new[] { RedirectUri },
                response_types = new[] { responseType },
                grant_types = new[] { GrantTypes.AuthorizationCode },
            }),
        };
        register.Headers.Authorization = new("Bearer", "initial-token");

        using var response = await client.SendAsync(register);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.InvalidClientMetadata, error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Omitted_Mode_Uses_Fragment_For_Hybrid_Error() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        await SeedAsync(host, "hybrid-not-registered", [ResponseTypes.Code], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(AuthorizeUrl("hybrid-not-registered", "code id_token"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(RedirectUri, response.Headers.Location!.GetLeftPart(UriPartial.Path));
        var fragment = HttpUtility.ParseQueryString(response.Headers.Location.Fragment.TrimStart('#'));
        Assert.Equal(OAuthErrors.UnauthorizedClient, fragment[Parameters.Error]);
        Assert.Equal("s-1", fragment[Parameters.State]);
        Assert.Equal(string.Empty, response.Headers.Location.Query);
    }

    [Fact]
    public async Task Pure_Implicit_IdToken_Uses_Discovery_Interaction_And_Fragment_Callback() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        await SeedAsync(host, "implicit-client", [ResponseTypes.IdToken], [GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);

        using var discoveryResponse = await client.GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.OK, discoveryResponse.StatusCode);
        using var discovery = await JsonDocument.ParseAsync(await discoveryResponse.Content.ReadAsStreamAsync());
        Assert.Contains(ResponseTypes.IdToken, Values(discovery.RootElement, "response_types_supported"));
        Assert.Contains(GrantTypes.Implicit, Values(discovery.RootElement, "grant_types_supported"));
        Assert.Contains(ResponseModes.Fragment, Values(discovery.RootElement, "response_modes_supported"));

        using var callback = await ApproveAsync(
            client,
            AuthorizeUrl("implicit-client", ResponseTypes.IdToken),
            ResponseModes.Fragment);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(RedirectUri, callback.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal(string.Empty, callback.Headers.Location.Query);
        var fragment = HttpUtility.ParseQueryString(callback.Headers.Location.Fragment.TrimStart('#'));
        Assert.Equal("s-1", fragment[Parameters.State]);
        Assert.Null(fragment[Parameters.Code]);
        Assert.Null(fragment[Parameters.AccessToken]);
        var idToken = fragment[Parameters.IdToken];
        Assert.False(string.IsNullOrWhiteSpace(idToken));
        var jwt = new JsonWebToken(idToken);
        Assert.Equal("https://localhost", jwt.Issuer);
        Assert.Equal("implicit-client", Assert.Single(jwt.Audiences));
        Assert.Equal("users/u-1", jwt.Subject);
        Assert.Equal("n-1", jwt.GetClaim("nonce").Value);
    }

    [Fact]
    public async Task Explicit_FormPost_For_None_Returns_State_Without_Tokens() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        await SeedAsync(host, "none-client", [ResponseTypes.None], []);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);

        using var callback = await ApproveAsync(
            client,
            AuthorizeUrl("none-client", ResponseTypes.None, ResponseModes.FormPost),
            ResponseModes.FormPost);

        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Null(callback.Headers.Location);
        var html = await callback.Content.ReadAsStringAsync();
        Assert.Contains("name=\"state\"", html);
        Assert.Contains("value=\"s-1\"", html);
        Assert.DoesNotContain("name=\"code\"", html);
        Assert.DoesNotContain("name=\"access_token\"", html);
        Assert.DoesNotContain("name=\"id_token\"", html);
    }

    [Theory]
    [InlineData(ResponseTypes.Code, null, ResponseModes.Query)]
    [InlineData(ResponseTypes.IdToken, null, ResponseModes.Fragment)]
    [InlineData("code id_token", null, ResponseModes.Fragment)]
    [InlineData(ResponseTypes.Code, ResponseModes.Fragment, ResponseModes.Fragment)]
    [InlineData(ResponseTypes.IdToken, ResponseModes.FormPost, ResponseModes.FormPost)]
    [InlineData("code id_token", ResponseModes.FormPost, ResponseModes.FormPost)]
    public async Task Empty_Mode_Allow_List_Uses_Built_In_Modes_For_Terminal_Denial(
        string responseType, string? requestedMode, string mode
    ) {
        using var host = new WebAppFactory().WithHistoricalFlows().WithServices(services => {
            services.PostConfigure<SchemataAuthorizationOptions>(options => options.AllowedResponseModes.Clear());
        });
        await SeedAsync(host, "denied-client", [responseType], [GrantTypes.AuthorizationCode, GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        using var authorize = await client.GetAsync(AuthorizeUrl("denied-client", responseType, requestedMode, pkce: true));
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var interaction = authorize.Headers.Location!;
        Assert.Equal("https://localhost/interact", interaction.GetLeftPart(UriPartial.Path));

        using var callback = await client.DeleteAsync("/connect/interact" + interaction.Query);

        if (mode == ResponseModes.FormPost) {
            Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
            Assert.Null(callback.Headers.Location);
            Assert.True(callback.Headers.CacheControl?.NoStore);
            Assert.Contains(callback.Headers.Pragma, pragma => pragma.Name == "no-cache");
            var html = await callback.Content.ReadAsStringAsync();
            Assert.Contains($"action=\"{RedirectUri}\"", html);
            Assert.Contains("name=\"error\" value=\"access_denied\"", html);
            Assert.Contains("name=\"state\" value=\"s-1\"", html);
            Assert.Contains("name=\"iss\" value=\"https://localhost\"", html);
        } else {
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            var location = callback.Headers.Location!;
            Assert.Equal(RedirectUri, location.GetLeftPart(UriPartial.Path));
            Assert.Equal(string.Empty, mode == ResponseModes.Fragment ? location.Query : location.Fragment);
            var values = HttpUtility.ParseQueryString(mode == ResponseModes.Fragment
                ? location.Fragment.TrimStart('#')
                : location.Query);
            Assert.Equal(OAuthErrors.AccessDenied, values[Parameters.Error]);
            Assert.Equal("s-1", values[Parameters.State]);
            Assert.Equal("https://localhost", values[Claims.Issuer]);
            Assert.Null(values[Parameters.Code]);
        }

        using var replay = await client.DeleteAsync("/connect/interact" + interaction.Query);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Null(replay.Headers.Location);
    }

    [Fact]
    public async Task Form_Post_Grant_Rejection_From_A_Restricted_Allow_List_Is_Not_Cacheable() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithServices(services => {
            services.PostConfigure<SchemataAuthorizationOptions>(options => {
                options.AllowedResponseModes.Clear();
                options.AllowedResponseModes.Add(ResponseModes.FormPost);
            });
        });
        await SeedAsync(host, "hybrid-client", ["code id_token"], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var callback = await client.GetAsync(AuthorizeUrl("hybrid-client", "code id_token", ResponseModes.FormPost, pkce: true));

        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.True(callback.Headers.CacheControl?.NoStore);
        Assert.Contains(callback.Headers.Pragma, pragma => pragma.Name == "no-cache");
        var html = await callback.Content.ReadAsStringAsync();
        Assert.Contains($"action=\"{RedirectUri}\"", html);
        Assert.Contains("name=\"error\" value=\"unauthorized_client\"", html);
        Assert.Contains("name=\"state\" value=\"s-1\"", html);
        Assert.Contains("name=\"iss\" value=\"https://localhost\"", html);
    }

    [Fact]
    public async Task Failed_Host_Login_Does_Not_Consume_The_Validated_Interaction() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        await SeedAsync(host, "code-client-alt", [ResponseTypes.Code], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        using var authorize = await client.GetAsync(AuthorizeUrl("code-client-alt", ResponseTypes.Code, ResponseModes.FormPost, pkce: true));
        var interaction = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query);

        FormUrlEncodedContent Approval() => new(new Dictionary<string, string> {
            [Parameters.Code] = interaction[Parameters.Code]!,
            [Parameters.CodeType] = interaction[Parameters.CodeType]!,
        });

        using var failed = await client.PostAsync("/connect/interact", Approval());
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        Assert.Null(failed.Headers.Location);

        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
        using var callback = await client.PostAsync("/connect/interact", Approval());
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.True(callback.Headers.CacheControl?.NoStore);
        var html = await callback.Content.ReadAsStringAsync();
        Assert.Contains($"action=\"{RedirectUri}\"", html);
        Assert.Contains("name=\"code\"", html);
        Assert.Contains("name=\"state\" value=\"s-1\"", html);
        Assert.Contains("name=\"iss\" value=\"https://localhost\"", html);
    }

    [Fact]
    public async Task Auto_Approval_Uses_The_Form_Post_Callback_Selected_For_That_Request() {
        using var host = new WebAppFactory().WithAuthenticatedInteraction();
        await SeedAsync(host, "auto-client", [ResponseTypes.Code], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
        using var approval = await ApproveAsync(
            client, AuthorizeUrl("auto-client", ResponseTypes.Code, pkce: true), ResponseModes.Query);
        Assert.Equal(RedirectUri, approval.Headers.Location!.GetLeftPart(UriPartial.Path));

        var authorize = AuthorizeUrl("auto-client", ResponseTypes.Code, ResponseModes.FormPost, pkce: true);
        using var callback = await client.GetAsync(authorize + "&prompt=none");

        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Null(callback.Headers.Location);
        Assert.True(callback.Headers.CacheControl?.NoStore);
        var html = await callback.Content.ReadAsStringAsync();
        Assert.Contains($"action=\"{RedirectUri}\"", html);
        Assert.Contains("name=\"code\"", html);
        Assert.Contains("name=\"state\" value=\"s-1\"", html);
        Assert.Contains("name=\"iss\" value=\"https://localhost\"", html);
        Assert.DoesNotContain("name=\"error\"", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Token_In_Query_Is_Rejected_Unless_The_Safety_Policy_Is_Relaxed(bool relaxed) {
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction().WithServices(services => {
            if (relaxed) {
                services.Configure<CodeFlowOptions>(options => options.RelaxResponseModeSafety());
            }
        });
        await SeedAsync(host, "implicit-query-client", [ResponseTypes.IdToken], [GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
        var url = AuthorizeUrl("implicit-query-client", ResponseTypes.IdToken, ResponseModes.Query);
        using var callback = relaxed
            ? await ApproveAsync(client, url, ResponseModes.Query)
            : await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = callback.Headers.Location!;
        Assert.Equal(RedirectUri, location.GetLeftPart(UriPartial.Path));
        var parameters = HttpUtility.ParseQueryString(relaxed ? location.Query : location.Fragment.TrimStart('#'));
        Assert.Equal("s-1", parameters[Parameters.State]);
        Assert.Equal("https://localhost", parameters[Claims.Issuer]);
        if (relaxed) {
            Assert.False(string.IsNullOrWhiteSpace(parameters[Parameters.IdToken]));
        } else {
            Assert.Equal(OAuthErrors.InvalidRequest, parameters[Parameters.Error]);
            Assert.Null(parameters[Parameters.IdToken]);
            Assert.Empty(location.Query);
        }
    }

    [Fact]
    public async Task None_Cannot_Be_Combined_With_Another_Response_Type() {
        using var host = new WebAppFactory().WithHistoricalFlows();
        await SeedAsync(host, "none-client", [ResponseTypes.None, "code none"], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(AuthorizeUrl("none-client", "none code"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
        Assert.Equal(OAuthErrors.InvalidRequest, query[Parameters.Error]);
        Assert.Equal("s-1", query[Parameters.State]);
        Assert.Equal(string.Empty, response.Headers.Location.Fragment);
    }

    [Fact]
    public async Task Omitted_Mode_With_A_Disallowed_Default_Is_A_Bare_400() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithServices(services => {
            services.Configure<SchemataAuthorizationOptions>(options => {
                options.AllowedResponseModes.Clear();
                options.AllowedResponseModes.Add(ResponseModes.FormPost);
            });
        });
        await SeedAsync(host, "hybrid-client", ["code id_token"], [GrantTypes.AuthorizationCode, GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(AuthorizeUrl("hybrid-client", "code id_token"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pkce_Rejection_Uses_The_Validated_Hybrid_Fragment() {
        using var host = new WebAppFactory().WithHistoricalFlows().WithServices(services => {
            services.Configure<CodeFlowOptions>(options => {
                options.RequirePkce = true;
                options.RequirePkceS256 = true;
            });
        });
        await SeedAsync(host, "hybrid-client", ["code id_token"], [GrantTypes.AuthorizationCode, GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(AuthorizeUrl("hybrid-client", "code id_token"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fragment = HttpUtility.ParseQueryString(response.Headers.Location!.Fragment.TrimStart('#'));
        Assert.Equal(OAuthErrors.InvalidRequest, fragment[Parameters.Error]);
        Assert.Equal("s-1", fragment[Parameters.State]);
    }

    [Fact]
    public async Task Missing_Implicit_Grant_Uses_The_Validated_Hybrid_Fragment() {
        using var host = new WebAppFactory().WithHistoricalFlows();
        await SeedAsync(host, "hybrid-client", ["code id_token"], [GrantTypes.AuthorizationCode]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(AuthorizeUrl("hybrid-client", "code id_token", pkce: true));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var fragment = HttpUtility.ParseQueryString(response.Headers.Location!.Fragment.TrimStart('#'));
        Assert.Equal(OAuthErrors.UnauthorizedClient, fragment[Parameters.Error]);
        Assert.Equal("s-1", fragment[Parameters.State]);
    }

    [Fact]
    public async Task Invalid_Redirect_Never_Receives_A_Callback() {
        using var host = new WebAppFactory().WithHistoricalFlows();
        await SeedAsync(host, "implicit-client", [ResponseTypes.IdToken], [GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(
            AuthorizeUrl("implicit-client", ResponseTypes.IdToken).Replace(
                Uri.EscapeDataString(RedirectUri),
                Uri.EscapeDataString("https://evil.example/cb"),
                StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequest, error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Disabled_Historical_Flows_Are_Not_Advertised_Or_Executed() {
        using var host = new WebAppFactory();
        await SeedAsync(host, "implicit-client", [ResponseTypes.IdToken], [GrantTypes.Implicit]);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var discoveryResponse = await client.GetAsync("/.well-known/openid-configuration");
        using var discovery = await JsonDocument.ParseAsync(await discoveryResponse.Content.ReadAsStreamAsync());
        Assert.DoesNotContain(ResponseTypes.IdToken, Values(discovery.RootElement, "response_types_supported"));
        Assert.DoesNotContain("code id_token", Values(discovery.RootElement, "response_types_supported"));
        Assert.DoesNotContain(ResponseTypes.None, Values(discovery.RootElement, "response_types_supported"));
        Assert.DoesNotContain(GrantTypes.Implicit, Values(discovery.RootElement, "grant_types_supported"));

        using var response = await client.GetAsync(AuthorizeUrl("implicit-client", ResponseTypes.IdToken));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task None_Response_Flow_Runs_EndUser_Admission_Check() {
        var subjects = new InactiveSubjectProvider();
        using var host = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction()
            .WithServices(services => services.AddSingleton<ISubjectProvider>(subjects));
        await SeedAsync(host, "none-client", [ResponseTypes.None], []);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);

        using var callback = await ApproveAsync(
            client,
            AuthorizeUrl("none-client", ResponseTypes.None, ResponseModes.FormPost),
            ResponseModes.FormPost);

        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Equal(1, subjects.Validations);
        Assert.True(callback.Headers.CacheControl?.NoStore);
        var html = await callback.Content.ReadAsStringAsync();
        Assert.Contains("name=\"error\" value=\"invalid_grant\"", html);
        Assert.Contains("name=\"state\" value=\"s-1\"", html);
    }

    private static string AuthorizeUrl(
        string clientId,
        string responseType,
        string? responseMode = null,
        bool pkce = false,
        bool oauthOnly = false
    ) {
        var url = "/connect/authorize?client_id=" + Uri.EscapeDataString(clientId)
                + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                + "&response_type=" + Uri.EscapeDataString(responseType)
                + (oauthOnly ? "&scope=api&state=s-1" : "&scope=openid&state=s-1&nonce=n-1");
        if (responseMode is not null) {
            url += "&response_mode=" + Uri.EscapeDataString(responseMode);
        }

        if (pkce) {
            url += "&code_challenge=" + Challenge + "&code_challenge_method=S256";
        }

        return url;
    }

    private static async Task SeedAsync(
        WebAppFactory host,
        string clientId,
        string[] responseTypes,
        string[] grantTypes
    ) {
        await using var scope = host.Services.CreateAsyncScope();
        var applications = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        await applications.CreateAsync(new() {
            Name = clientId,
            ClientId = clientId,
            TokenEndpointAuthMethod = ClientAuthMethods.None,
            RedirectUris = [RedirectUri],
            Permissions = ["e:/Connect/Authorize"],
            ResponseTypes = responseTypes,
            GrantTypes = grantTypes,
            Scope = Scopes.OpenId,
        });
    }

    private static async Task<HttpResponseMessage> ApproveAsync(
        HttpClient client,
        string authorizeUrl,
        string expectedMode
    ) {
        using var authorize = await client.GetAsync(authorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var location = authorize.Headers.Location!;
        Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));
        var interaction = HttpUtility.ParseQueryString(location.Query);

        using var details = await client.GetAsync("/connect/interact" + location.Query);
        Assert.Equal(HttpStatusCode.OK, details.StatusCode);
        using var document = await JsonDocument.ParseAsync(await details.Content.ReadAsStreamAsync());
        Assert.Equal(expectedMode,
            document.RootElement.GetProperty("request").GetProperty("response_mode").GetString());

        return await client.PostAsync("/connect/interact", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["code"] = interaction[Parameters.Code]!,
            ["code_type"] = interaction["code_type"]!,
        }));
    }

    private static string[] Values(JsonElement document, string property) {
        return [.. document.GetProperty(property).EnumerateArray().Select(value => value.GetString()!)];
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
}
