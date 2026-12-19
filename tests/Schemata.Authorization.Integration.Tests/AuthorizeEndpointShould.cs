using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class AuthorizeEndpointShould : IClassFixture<WebAppFactory>
{
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private readonly HttpClient _client;
    private readonly WebAppFactory _factory;

    public AuthorizeEndpointShould(WebAppFactory factory) {
        _factory = factory;
        _client = factory.CreateClient(new() { AllowAutoRedirect = false });
    }

    [Fact]
    public async Task RedirectToTheInteractionUri_WhenThereIsNoSession() {
        var response = await _client.GetAsync(Authorize());

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);

        var location = response.Headers.Location!;
        Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));

        var query = HttpUtility.ParseQueryString(location.Query);
        Assert.False(string.IsNullOrWhiteSpace(query["code"]));
        Assert.False(string.IsNullOrWhiteSpace(query["code_type"]));
    }

    [Fact]
    public async Task RedirectToTheInteractionUri_WhenPromptIsLogin() {
        var response = await _client.GetAsync($"{Authorize()}&prompt=login");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://localhost/interact", response.Headers.Location!.GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public async Task StillRaiseLoginRequired_WhenPromptIsNone() {
        var response = await _client.GetAsync($"{Authorize()}&prompt=none");

        // OIDC Core 3.1.2.6: a prompt=none authentication failure returns login_required through
        // the validated authorization redirect (issue #135 finalization), not a JSON body.
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
        Assert.Equal("login_required", query["error"]);
        Assert.Equal("xyz", query["state"]);
    }

    [Fact]
    public async Task Answer_An_Unsupported_Response_Mode_With_A_Parameter_Free_400_And_No_Callback() {
        // OIDC Core §3.1.2.6: an unsupported response mode has no legal delivery encoding, so
        // the endpoint answers the bare HTTP 400 — empty body, no Location.
        var response = await _client.GetAsync($"{Authorize()}&response_mode=carrier-pigeon");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Answer_An_Unsupported_Response_Mode_With_The_Par_Json_Error() {
        // RFC 9126 §2.3: the PAR endpoint answers request errors with the RFC 6749 §5.2 JSON
        // error response; the parameter-free 400 applies only to the interactive endpoint.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            [Parameters.ClientId]     = "code-client",
            [Parameters.ClientSecret] = "code-secret",
            [Parameters.RedirectUri]  = "https://localhost/callback",
            [Parameters.ResponseType] = "code",
            [Parameters.ResponseMode] = "carrier-pigeon",
        });

        using var response = await _client.PostAsync("/Connect/Par", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequest, error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Par_Only_Host_Does_Not_Offer_An_Unredeemable_Handle() {
        using var factory = new WebAppFactory().WithEnvironment("ParOnly");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var oidcDiscovery = await client.GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.NotFound, oidcDiscovery.StatusCode);

        using var discovery = await client.GetAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        using var metadata = await JsonDocument.ParseAsync(await discovery.Content.ReadAsStreamAsync());
        Assert.False(metadata.RootElement.TryGetProperty("pushed_authorization_request_endpoint", out _));
        Assert.False(metadata.RootElement.TryGetProperty("authorization_endpoint", out _));

        using var response = await client.PostAsync("/connect/par", new FormUrlEncodedContent(ParFields()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(OAuthErrors.InvalidRequest, error.RootElement.GetProperty(Parameters.Error).GetString());
        Assert.False(error.RootElement.TryGetProperty(Parameters.RequestUri, out _));
    }

    [Theory]
    [InlineData(Parameters.RedirectUri, null, OAuthErrors.InvalidRequest)]
    [InlineData(Parameters.ResponseType, "unsupported", OAuthErrors.UnsupportedResponseType)]
    [InlineData(Parameters.Scope, "unregistered", OAuthErrors.InvalidScope)]
    [InlineData(Parameters.CodeChallenge, null, OAuthErrors.InvalidRequest)]
    public async Task Par_Rejects_Inadmissible_Requests_Without_A_Callback_Or_Handle(
        string parameter, string? value, string expectedError
    ) {
        var fields = ParFields();
        if (value is null) {
            fields.Remove(parameter);
            if (parameter == Parameters.CodeChallenge) {
                fields.Remove(Parameters.CodeChallengeMethod);
            }
        } else {
            fields[parameter] = value;
        }

        var count = await CountPushedRequests(_factory);
        using var response = await _client.PostAsync("/connect/par", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(expectedError, error.RootElement.GetProperty(Parameters.Error).GetString());
        Assert.False(error.RootElement.TryGetProperty(Parameters.RequestUri, out _));
        Assert.Equal(count, await CountPushedRequests(_factory));
    }

    [Fact]
    public async Task Redeem_A_Pushed_Request_Only_Once_And_Only_For_The_Original_Client() {
        using var discovery = await _client.GetAsync("/.well-known/openid-configuration");
        using var metadata = await JsonDocument.ParseAsync(await discovery.Content.ReadAsStreamAsync());
        Assert.Equal("https://localhost/connect/par", metadata.RootElement.GetProperty("pushed_authorization_request_endpoint").GetString(),
            ignoreCase: true);
        Assert.Equal("https://localhost/connect/authorize", metadata.RootElement.GetProperty("authorization_endpoint").GetString(),
            ignoreCase: true);

        var fields = ParFields();
        fields[Parameters.ResponseMode] = ResponseModes.FormPost;
        using var pushed = await _client.PostAsync("/connect/par", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
        using var data = await JsonDocument.ParseAsync(await pushed.Content.ReadAsStreamAsync());
        var url = "/connect/authorize?request_uri=" + Uri.EscapeDataString(data.RootElement.GetProperty(Parameters.RequestUri).GetString()!);

        using var wrongClient = await _client.GetAsync(url + "&client_id=browser-client");
        Assert.Equal(HttpStatusCode.BadRequest, wrongClient.StatusCode);
        Assert.Null(wrongClient.Headers.Location);

        using var authorize = await _client.GetAsync(url + "&client_id=code-client");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var location = authorize.Headers.Location!;
        Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));

        using var denial = await _client.DeleteAsync("/connect/interact" + location.Query);
        Assert.Equal(HttpStatusCode.OK, denial.StatusCode);
        var callback = await denial.Content.ReadAsStringAsync();
        Assert.Contains("action=\"https://localhost/callback\"", callback);
        Assert.Contains("name=\"error\" value=\"access_denied\"", callback);
        Assert.Contains("name=\"state\" value=\"xyz\"", callback);
        Assert.Contains("name=\"iss\" value=\"https://localhost\"", callback);

        using var replay = await _client.GetAsync(url + "&client_id=code-client");
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Null(replay.Headers.Location);
    }

    private static async Task<int> CountPushedRequests(WebAppFactory factory) {
        await using var scope = factory.Services.CreateAsyncScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        return await db.Tokens.CountAsync(token => token.Type == TokenTypes.ParRequest);
    }

    private static Dictionary<string, string> ParFields() => new() {
        [Parameters.ClientId] = "code-client",
        [Parameters.ClientSecret] = "code-secret",
        [Parameters.RedirectUri] = "https://localhost/callback",
        [Parameters.ResponseType] = ResponseTypes.Code,
        [Parameters.Scope] = Scopes.OpenId,
        [Parameters.CodeChallenge] = Challenge,
        [Parameters.CodeChallengeMethod] = "S256",
        [Parameters.State] = "xyz",
    };

    private static string Authorize() {
        return "/connect/authorize"
             + "?client_id=browser-client"
             + "&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
             + "&response_type=code"
             + "&state=xyz"
             + $"&code_challenge={Challenge}"
             + "&code_challenge_method=S256";
    }
}
