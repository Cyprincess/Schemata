using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class AuthorizationNavigationShould
{
    private const string State = "client state & one";
    private const string AuthorizePath = "/Connect/Authorize";
    private const string InteractPath = "/Connect/Interact";

    [Theory]
    [InlineData("query")]
    [InlineData("fragment")]
    [InlineData("form_post")]
    public async Task Deny_Consent_With_A_Navigation_Callback_In_The_Selected_Mode(string mode) {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        using var authorize = await client.GetAsync(AuthorizePath + "?" + Encode(AuthorizeFields(mode)));
        var interaction = ReadInteraction(authorize);
        var opState = Assert.Single(authorize.Headers.GetValues("Set-Cookie"), static value =>
            value.StartsWith("schemata.opstate=", StringComparison.Ordinal)).Split(';')[0]["schemata.opstate=".Length..];
        var antiforgery = await client.GetStringAsync(authorize.Headers.Location!.PathAndQuery);
        var denial = Denial(interaction, antiforgery);
        denial["redirect_uri"] = "https://unregistered.example/replaced";
        denial["state"] = "replaced-state";
        denial["response_mode"] = mode == "query" ? "fragment" : "query";
        denial["session_state"] = "replaced-session";

        using var callback = await PostAsync(client, InteractPath, denial);
        string? sessionState;
        if (mode == "form_post") {
            Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
            Assert.Null(callback.Headers.Location);
            Assert.Equal("text/html", callback.Content.Headers.ContentType?.MediaType);
            var html = await callback.Content.ReadAsStringAsync();
            Assert.Contains($"<form method=\"post\" action=\"{LogoutTestProgram.NavigationCallback}\">", html, StringComparison.Ordinal);
            Assert.Contains("name=\"error\" value=\"access_denied\"", html, StringComparison.Ordinal);
            Assert.Contains($"name=\"state\" value=\"{WebUtility.HtmlEncode(State)}\"", html, StringComparison.Ordinal);
            Assert.Contains("name=\"iss\" value=\"https://localhost\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"code\"", html, StringComparison.Ordinal);
            sessionState = Regex.Match(html, "name=\"session_state\" value=\"([^\"]+)\"").Groups[1].Value;
        } else {
            var values = ReadRedirect(callback, mode);
            Assert.Equal("access_denied", values["error"]);
            Assert.Equal(State, values["state"]);
            Assert.Equal("https://localhost", values["iss"]);
            Assert.Null(values["code"]);
            sessionState = values["session_state"];
        }

        Assert.NotNull(sessionState);
        var parts = sessionState.Split('.');
        Assert.Equal(2, parts.Length);
        Assert.NotEmpty(parts[1]);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"navigation-client https://client.example {opState} {parts[1]}"));
        var expectedHash = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expectedHash, parts[0]);
        Assert.True(callback.Headers.CacheControl?.NoStore);

        using var replay = await PostAsync(client, InteractPath, denial);
        await AssertLocalError(replay, "invalid_grant");
    }

    [Fact]
    public async Task Get_Only_Reads_Consent_And_Delete_Still_Delivers_A_Denial_Without_Oidc_State() {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        var fields = AuthorizeFields("query");
        fields.Remove("scope");
        fields.Remove("nonce");
        fields["session_state"] = "not-server-state";
        using var authorize = await client.GetAsync(AuthorizePath + "?" + Encode(fields));
        var interaction = ReadInteraction(authorize);
        var query = Encode(new() { ["code"] = interaction.Code, ["code_type"] = interaction.CodeType, ["action"] = "deny" });

        using var details = await client.GetAsync(InteractPath + "?" + query);
        Assert.Equal(HttpStatusCode.OK, details.StatusCode);
        using var document = await JsonDocument.ParseAsync(await details.Content.ReadAsStreamAsync());
        Assert.Equal("navigation-client", document.RootElement.GetProperty("application").GetProperty("client_id").GetString());

        using var denied = await client.DeleteAsync(InteractPath + "?" + query);
        var values = ReadRedirect(denied, "query");
        Assert.Equal("access_denied", values["error"]);
        Assert.Equal(State, values["state"]);
        Assert.Null(values["session_state"]);

        using var replay = await client.DeleteAsync(InteractPath + "?" + query);
        await AssertLocalError(replay, "invalid_grant");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_An_Unregistered_Callback_Before_Starting_The_Interaction(bool post) {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        var fields = AuthorizeFields("query");
        fields["redirect_uri"] = "https://unregistered.example/callback";

        using var response = post
            ? await PostAsync(client, AuthorizePath, fields)
            : await client.GetAsync(AuthorizePath + "?" + Encode(fields));
        await AssertLocalError(response, "invalid_request");
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    public async Task Reject_Unprotected_Consent_Posts_Before_Consuming_The_Interaction(string action) {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        using var authorize = await client.GetAsync(AuthorizePath + "?" + Encode(AuthorizeFields("query")));
        var interaction = ReadInteraction(authorize);
        var antiforgery = await client.GetStringAsync(authorize.Headers.Location!.PathAndQuery);
        var invalid = Denial(interaction, "not-the-form-token");
        invalid["action"] = action;

        using var rejected = await PostAsync(client, InteractPath, invalid);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Null(rejected.Headers.Location);

        using var denied = await PostAsync(client, InteractPath, Denial(interaction, antiforgery));
        Assert.Equal("access_denied", ReadRedirect(denied, "query")["error"]);
    }

    [Fact]
    public async Task Reject_An_Unknown_Consent_Action_Without_Consuming_The_Interaction() {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        using var authorize = await client.GetAsync(AuthorizePath + "?" + Encode(AuthorizeFields("query")));
        var interaction = ReadInteraction(authorize);
        var antiforgery = await client.GetStringAsync(authorize.Headers.Location!.PathAndQuery);
        var fields = Denial(interaction, antiforgery);
        fields["action"] = "save";

        using var rejected = await PostAsync(client, InteractPath, fields);
        await AssertLocalError(rejected, "invalid_request");

        using var denied = await PostAsync(client, InteractPath, Denial(interaction, antiforgery));
        Assert.Equal("access_denied", ReadRedirect(denied, "query")["error"]);
    }

    [Theory]
    [InlineData("GET", null, "Navigation")]
    [InlineData("GET", null, "NavigationWithIssuerPath")]
    [InlineData("POST", null, "Navigation")]
    [InlineData("OPTIONS", "GET", "Navigation")]
    [InlineData("OPTIONS", "POST", "Navigation")]
    [InlineData("OPTIONS", "DELETE", "Navigation")]
    [InlineData("OPTIONS", "DELETE", "NavigationWithIssuerPath")]
    public async Task Authorization_Does_Not_Grant_The_Hosts_Allowed_Origin(string method, string? preflight, string profile) {
        using var factory = new WebAppFactory(profile);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        var issuerPath = profile == "NavigationWithIssuerPath" ? "/issuer" : string.Empty;
        using var request = new HttpRequestMessage(new HttpMethod(method), issuerPath + AuthorizePath
            + (method == "GET" ? "?" + Encode(AuthorizeFields("query")) : string.Empty));
        request.Headers.Add("Origin", LogoutTestProgram.NavigationOrigin);
        if (preflight is not null) request.Headers.Add("Access-Control-Request-Method", preflight);
        if (method == "POST") request.Content = new FormUrlEncodedContent(AuthorizeFields("query"));

        using var response = await client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        if (preflight is null) {
            ReadInteraction(response);
        } else {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("POST", true)]
    [InlineData("OPTIONS", true)]
    [InlineData("OPTIONS", false)]
    public async Task Token_Uses_The_Host_Policy_For_Script_Reads(string method, bool allowed) {
        using var factory = new WebAppFactory("Navigation");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        var origin = allowed ? LogoutTestProgram.NavigationOrigin : "https://other.example";
        using var request = new HttpRequestMessage(new HttpMethod(method), "/Connect/Token");
        request.Headers.Add("Origin", origin);
        if (method == "OPTIONS") {
            request.Headers.Add("Access-Control-Request-Method", "POST");
        } else {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "authorization_code", ["client_id"] = "navigation-client", ["code"] = "missing",
            });
        }

        using var response = await client.SendAsync(request);
        if (allowed) {
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        } else {
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
        if (method == "POST") await AssertLocalError(response, "invalid_grant");
    }

    private static Dictionary<string, string> AuthorizeFields(string mode) => new() {
        ["client_id"] = "navigation-client", ["redirect_uri"] = LogoutTestProgram.NavigationCallback,
        ["response_type"] = "code", ["response_mode"] = mode, ["scope"] = "openid", ["state"] = State, ["nonce"] = "nonce",
        ["code_challenge"] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", ["code_challenge_method"] = "S256",
    };

    private static Dictionary<string, string> Denial((string Code, string CodeType) interaction, string antiforgery) => new() {
        ["code"] = interaction.Code, ["code_type"] = interaction.CodeType, ["action"] = "deny",
        ["__RequestVerificationToken"] = antiforgery,
    };

    private static (string Code, string CodeType) ReadInteraction(HttpResponseMessage authorize) {
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var location = Assert.IsType<Uri>(authorize.Headers.Location);
        Assert.EndsWith("/interact", location.AbsolutePath, StringComparison.Ordinal);
        var fields = HttpUtility.ParseQueryString(location.Query);
        Assert.False(string.IsNullOrWhiteSpace(fields["code"]));
        Assert.Equal("urn:schemata:authorization:token-type:interaction", fields["code_type"]);
        return (fields["code"]!, fields["code_type"]!);
    }

    private static NameValueCollection ReadRedirect(HttpResponseMessage callback, string mode) {
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = Assert.IsType<Uri>(callback.Headers.Location);
        Assert.Equal(LogoutTestProgram.NavigationCallback, location.GetLeftPart(UriPartial.Path));
        Assert.Empty(mode == "fragment" ? location.Query : location.Fragment);
        return HttpUtility.ParseQueryString(mode == "fragment" ? location.Fragment.TrimStart('#') : location.Query);
    }

    private static async Task AssertLocalError(HttpResponseMessage response, string error) {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(error, body.RootElement.GetProperty("error").GetString());
    }

    private static string Encode(Dictionary<string, string> fields) => string.Join("&", fields.Select(static pair =>
        $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> fields) {
        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync(path, content);
    }
}
