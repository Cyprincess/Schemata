using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class AuthorizeEndpointShould : IClassFixture<WebAppFactory>
{
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private readonly WebAppFactory _factory;

    public AuthorizeEndpointShould(WebAppFactory factory) {
        _factory = factory;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedirectToTheInteractionUri_WhenThereIsNoSession(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async unusedToken => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            var response = await client.GetAsync(Authorize());

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);

            var location = response.Headers.Location!;
            Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));

            var query = HttpUtility.ParseQueryString(location.Query);
            Assert.False(string.IsNullOrWhiteSpace(query["code"]));
            Assert.False(string.IsNullOrWhiteSpace(query["code_type"]));

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.authorize");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedirectToTheInteractionUri_WhenPromptIsLogin(bool alreadyAuthenticated) {
        await using var authenticated = alreadyAuthenticated ? new WebAppFactory().WithAuthenticatedInteraction() : null;
        using var client = (authenticated ?? _factory).CreateClient(new() { AllowAutoRedirect = false });
        if (authenticated is not null) {
            client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
            using var scope = authenticated.Services.CreateScope();
            var authorizations = scope.ServiceProvider.GetRequiredService<IAuthorizationManager<SchemataAuthorization>>();
            await authorizations.CreateAsync(new() {
                Application = "applications/browser-client",
                Subject = "users/u-1",
                Type = AuthorizationTypes.Permanent,
                Status = TokenStatuses.Valid,
                RedirectUri = "https://localhost/callback",
                ResponseType = ResponseTypes.Code,
                CodeChallengeMethod = "S256",
                Scopes = Scopes.OpenId,
            });
            using var silent = await client.GetAsync($"{Authorize()}&scope=openid&prompt=none");
            Assert.Equal(HttpStatusCode.Found, silent.StatusCode);
            var callback = Assert.IsType<Uri>(silent.Headers.Location);
            Assert.Equal("https://localhost/callback", callback.GetLeftPart(UriPartial.Path));
            Assert.False(string.IsNullOrWhiteSpace(HttpUtility.ParseQueryString(callback.Query)[Parameters.Code]));
        }

        var scopeParameter = alreadyAuthenticated ? "&scope=openid" : string.Empty;
        using var response = await client.GetAsync($"{Authorize()}{scopeParameter}&prompt=login");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var interaction = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal("https://localhost/interact", interaction.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(interaction.Query);
        Assert.False(string.IsNullOrWhiteSpace(query[Parameters.Code]));
        Assert.Equal(TokenTypeUris.Interaction, query[Parameters.CodeType]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StillRaiseLoginRequired_WhenPromptIsNone(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async unusedToken => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            var response = await client.GetAsync($"{Authorize()}&scope=openid&prompt=none");

            // OIDC Core 3.1.2.6: a prompt=none authentication failure returns login_required through
            // the validated authorization redirect (issue #135 finalization), not a JSON body.
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
            Assert.Equal("login_required", query["error"]);
            Assert.Equal("xyz", query["state"]);
            Assert.False(string.IsNullOrWhiteSpace(query["session_state"]));

            var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            Assert.Contains(setCookies, c => c.StartsWith("schemata.opstate=", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData("NoSession", "Testing")]
    [InlineData("Testing", "NoSession")]
    public async Task Session_State_Requires_Mirror_At_Origin_And_Advisor_On_Worker(string origin, string worker) {
        var factory = new WebAppFactory().WithEnvironment(origin).WithWorkerEnvironment(worker).WithRabbitMq();
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            using var response = await client.GetAsync($"{Authorize()}&scope=openid&prompt=none");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
            Assert.Equal(OAuthErrors.LoginRequired, query["error"]);
            Assert.Equal("xyz", query["state"]);
            Assert.Null(query["session_state"]);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.Contains(factory.Broker!.Requests, frame => frame.RoutingKey == "authorization.v1.authorize");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answer_An_Unsupported_Response_Mode_With_A_Parameter_Free_400_And_No_Callback(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async unusedToken => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            // OIDC Core §3.1.2.6: an unsupported response mode has no legal delivery encoding, so
            // the endpoint answers the bare HTTP 400 — empty body, no Location.
            var response = await client.GetAsync($"{Authorize()}&response_mode=carrier-pigeon");

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answer_An_Unsupported_Response_Mode_With_The_Par_Json_Error(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async unusedToken => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            // RFC 9126 §2.3: the PAR endpoint answers request errors with the RFC 6749 §5.2 JSON
            // error response; the parameter-free 400 applies only to the interactive endpoint.
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                [Parameters.ClientId]     = "code-client",
                [Parameters.ClientSecret] = "code-secret",
                [Parameters.RedirectUri]  = "https://localhost/callback",
                [Parameters.ResponseType] = "code",
                [Parameters.ResponseMode] = "carrier-pigeon",
            });

            using var response = await client.PostAsync("/Connect/Par", form);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.Equal(OAuthErrors.InvalidRequest, error.RootElement.GetProperty("error").GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Par_Renders_Local_Json_Without_Modifying_Advisor_Error(bool remote) {
        var rejection = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "pushed request denied");
        rejection.RedirectUri = "https://localhost/callback";
        rejection.ResponseMode = ResponseModes.FormPost;
        rejection.State = "prior-state";
        rejection.SessionState = "prior-session";
        rejection.OmitErrorParameters = true;
        var factory = new WebAppFactory().WithRabbitMq(remote).WithServices(services =>
            services.AddSingleton<IPushedAuthorizeAdvisor<SchemataApplication>>(new RejectPushedRequest(rejection)));
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            using var response = await client.PostAsync("/connect/par", new FormUrlEncodedContent(ParFields()));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            Assert.Equal(OAuthErrors.InvalidRequest, json.RootElement.GetProperty(Parameters.Error).GetString());
            Assert.Equal("pushed request denied", json.RootElement.GetProperty(Parameters.ErrorDescription).GetString());
            Assert.False(json.RootElement.TryGetProperty(Parameters.State, out _));
            Assert.False(json.RootElement.TryGetProperty("session_state", out _));
            Assert.Equal("https://localhost/callback", rejection.RedirectUri);
            Assert.Equal(ResponseModes.FormPost, rejection.ResponseMode);
            Assert.Equal("prior-state", rejection.State);
            Assert.Equal("prior-session", rejection.SessionState);
            Assert.True(rejection.OmitErrorParameters);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Par_Only_Host_Does_Not_Offer_An_Unredeemable_Handle(bool remote) {
        var factory = new WebAppFactory().WithEnvironment("ParOnly").WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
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

            if (remote) {
                Assert.DoesNotContain("authorization.v1.authorize", factory.Broker!.Bindings);
                Assert.Contains("authorization.v1.par", factory.Broker.Bindings);
            }
        });
    }

    [Theory]
    [InlineData(Parameters.RedirectUri, null, OAuthErrors.InvalidRequest)]
    [InlineData(Parameters.ResponseType, "unsupported", OAuthErrors.UnsupportedResponseType)]
    [InlineData(Parameters.Scope, "unregistered", OAuthErrors.InvalidScope)]
    [InlineData(Parameters.CodeChallenge, null, OAuthErrors.InvalidRequest)]
    public async Task Par_Rejects_Inadmissible_Requests_Without_A_Callback_Or_Handle(
        string parameter, string? value, string expectedError
    ) {
        using var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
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
        using var response = await client.PostAsync("/connect/par", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var error = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(expectedError, error.RootElement.GetProperty(Parameters.Error).GetString());
        Assert.False(error.RootElement.TryGetProperty(Parameters.RequestUri, out _));
        Assert.Equal(count, await CountPushedRequests(_factory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redeem_A_Pushed_Request_Only_Once_And_Only_For_The_Original_Client(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async unusedToken => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            using var discovery = await client.GetAsync("/.well-known/openid-configuration");
            using var metadata = await JsonDocument.ParseAsync(await discovery.Content.ReadAsStreamAsync());
            Assert.Equal("https://localhost/connect/par", metadata.RootElement.GetProperty("pushed_authorization_request_endpoint").GetString(),
                ignoreCase: true);
            Assert.Equal("https://localhost/connect/authorize", metadata.RootElement.GetProperty("authorization_endpoint").GetString(),
                ignoreCase: true);

            var fields = ParFields();
            fields[Parameters.ResponseMode] = ResponseModes.FormPost;
            using var pushed = await client.PostAsync("/connect/par", new FormUrlEncodedContent(fields));
            Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
            using var data = await JsonDocument.ParseAsync(await pushed.Content.ReadAsStreamAsync());
            var url = "/connect/authorize?request_uri=" + Uri.EscapeDataString(data.RootElement.GetProperty(Parameters.RequestUri).GetString()!);

            using var wrongClient = await client.GetAsync(url + "&client_id=browser-client");
            Assert.Equal(HttpStatusCode.BadRequest, wrongClient.StatusCode);
            Assert.Null(wrongClient.Headers.Location);

            using var authorize = await client.GetAsync(url + "&client_id=code-client");
            Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
            var location = authorize.Headers.Location!;
            Assert.Equal("https://localhost/interact", location.GetLeftPart(UriPartial.Path));

            using var denial = await client.DeleteAsync("/connect/interact" + location.Query);
            Assert.Equal(HttpStatusCode.OK, denial.StatusCode);
            var callback = await denial.Content.ReadAsStringAsync();
            Assert.Contains("action=\"https://localhost/callback\"", callback);
            Assert.Contains("name=\"error\" value=\"access_denied\"", callback);
            Assert.Contains("name=\"state\" value=\"xyz\"", callback);
            Assert.Contains("name=\"iss\" value=\"https://localhost\"", callback);

            using var replay = await client.GetAsync(url + "&client_id=code-client");
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Null(replay.Headers.Location);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_Authorize_And_Interaction_With_Single_Issuance_And_No_Worker_HttpContext(bool remote) {
        var probe = new WorkerAuthorizeProbe();
        var factory = new WebAppFactory()
            .WithAuthenticatedInteraction()
            .WithWorkerServices(services => services.AddSingleton<IAuthorizeAdvisor<SchemataApplication>>(probe))
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);

            var authorize = await client.GetAsync(
                "/connect/authorize?client_id=code-client&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
                + "&response_type=code&scope=openid&state=s-1"
                + $"&code_challenge={Challenge}&code_challenge_method=S256");
            Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
            var interactionLocation = authorize.Headers.Location!;
            Assert.Equal("https://localhost/interact", interactionLocation.GetLeftPart(UriPartial.Path));

            var details = await client.GetAsync("/connect/interact" + interactionLocation.Query);
            Assert.Equal(HttpStatusCode.OK, details.StatusCode);
            using var detailsJson = JsonDocument.Parse(await details.Content.ReadAsStringAsync());
            Assert.Equal(InteractionTypes.Authorize, detailsJson.RootElement.GetProperty("type").GetString());

            var query = HttpUtility.ParseQueryString(interactionLocation.Query);
            var approve = await client.PostAsync("/connect/interact", new FormUrlEncodedContent(new Dictionary<string, string> {
                ["code"]      = query["code"]!,
                ["code_type"] = query["code_type"]!,
            }));
            Assert.Equal(HttpStatusCode.Found, approve.StatusCode);
            var callbackQuery = HttpUtility.ParseQueryString(approve.Headers.Location!.Query);
            var authCode      = callbackQuery["code"];
            var sessionState  = callbackQuery["session_state"];
            Assert.False(string.IsNullOrWhiteSpace(authCode));
            Assert.False(string.IsNullOrWhiteSpace(sessionState));

            await using var scope = factory.Services.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            Assert.Equal(1, await db.Tokens.CountAsync(t => t.Type == TokenTypes.AuthorizationCode));

            if (remote) {
                Assert.True(probe.Called);
                Assert.False(probe.SawHttpContext);
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.authorize");
                Assert.Contains(factory.Broker.Requests, f => f.RoutingKey == "authorization.v1.interaction-details");
                Assert.Contains(factory.Broker.Requests, f => f.RoutingKey == "authorization.v1.interaction-approve");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Denial_Uses_The_Op_State_From_Login_After_Authorize(bool remote) {
        const string password = "Valid-Pass123!";
        const string username = "consent-denial";
        const string cookie = "schemata.opstate=";
        var factory = new WebAppFactory().WithEnvironment("Logout").WithRabbitMq(remote);
        await factory.RunAsync(async ct => {
            await using (var scope = factory.Services.CreateAsyncScope()) {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
                var created = await users.CreateAsync(new() { Name = username, UserName = username }, password);
                Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Code)));
            }

            using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
            using var authorize = await client.GetAsync(BrowserAuthorize("after-login", ResponseModes.Query), ct);
            Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
            var interaction = HttpUtility.ParseQueryString(Assert.IsType<Uri>(authorize.Headers.Location).Query);
            var anonymousState = ReadOpState(authorize);

            using var login = await client.PostAsJsonAsync("/Authenticate/Login",
                new { username, password, use_cookies = true }, ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var authenticatedState = ReadOpState(login);
            Assert.NotEqual(anonymousState, authenticatedState);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                [Parameters.Code] = interaction[Parameters.Code]!,
                [Parameters.CodeType] = interaction[Parameters.CodeType]!,
                ["action"] = "deny",
            });
            using var denied = await client.PostAsync("/connect/interact", form, ct);

            Assert.Equal(HttpStatusCode.Found, denied.StatusCode);
            var callback = Assert.IsType<Uri>(denied.Headers.Location);
            Assert.Equal("https://localhost/callback", callback.GetLeftPart(UriPartial.Path));
            var parameters = HttpUtility.ParseQueryString(callback.Query);
            Assert.Equal(OAuthErrors.AccessDenied, parameters[Parameters.Error]);
            Assert.Equal("after-login", parameters[Parameters.State]);
            var sessionState = Assert.IsType<string>(parameters[Parameters.SessionState]);
            var parts = sessionState.Split('.');
            Assert.Equal(2, parts.Length);
            Assert.NotEmpty(parts[1]);
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"code-client https://localhost {authenticatedState} {parts[1]}"));
            Assert.Equal(Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_'), parts[0]);

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, request => request.RoutingKey == "authorization.v1.interaction-deny");
            }
        });

        static string ReadOpState(HttpResponseMessage response) => Uri.UnescapeDataString(
            Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith(cookie, StringComparison.Ordinal))
                .Split(';')[0][cookie.Length..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Return_Challenge_From_Authorize_Across_The_Boundary(bool remote) {
        var factory = new WebAppFactory()
            .WithAuthenticatedInteraction()
            .WithServices(services => services.AddSingleton<IAuthorizeAdvisor<SchemataApplication>, ChallengeAuthorizeAdvisor>())
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            var response = await client.GetAsync(Authorize());
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.authorize");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_Two_Browser_Session_Operations_In_Order_Within_One_Request(bool remote) {
        var advisor = new TwoBrowserOpsAdvisor();
        var factory = new WebAppFactory()
            .WithAuthenticatedInteraction()
            .WithServices(services => {
                services.AddSingleton<IAuthorizeAdvisor<SchemataApplication>>(advisor);
                ReplaceResponseContext(services);
            })
            .WithWorkerServices(ReplaceResponseContext)
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
            client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
            var priorSid = "prior-sid|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("users/u-1"));
            client.DefaultRequestHeaders.Add("Cookie", $"schemata.opstate=old-state; schemata.opstate.sid={priorSid}");

            var response = await client.GetAsync(
                "/connect/authorize?client_id=code-client&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
                + "&response_type=code&scope=openid&state=two-ops"
                + $"&code_challenge={Challenge}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(advisor.ReissuedSid));
            Assert.NotEqual("prior-sid", advisor.ReissuedSid);
            Assert.True(advisor.ClearedBeforeReissue);

            var cookies = response.Headers.GetValues("Set-Cookie").ToArray();
            var sidHeaders = cookies.Where(c => c.StartsWith("schemata.opstate.sid=", StringComparison.Ordinal)).ToArray();
            var stateHeaders = cookies.Where(c => c.StartsWith("schemata.opstate=", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, sidHeaders.Length);
            Assert.StartsWith("schemata.opstate.sid=;", sidHeaders[0], StringComparison.Ordinal);
            Assert.Contains("expires=", sidHeaders[0], StringComparison.OrdinalIgnoreCase);
            var persistedSid = Uri.UnescapeDataString(sidHeaders[1].Split(';')[0])["schemata.opstate.sid=".Length..].Split('|')[0];
            Assert.Equal(advisor.ReissuedSid, persistedSid);
            Assert.Equal(2, stateHeaders.Length);
            Assert.DoesNotContain("schemata.opstate=old-state", stateHeaders[^1], StringComparison.Ordinal);

            using var next = await client.GetAsync(BrowserAuthorize("no-ops", ResponseModes.Query));
            Assert.Equal(HttpStatusCode.Found, next.StatusCode);
            Assert.Equal(response.Headers.Location, next.Headers.Location);
            Assert.False(next.Headers.Contains("Set-Cookie"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Serve_CheckSession_Iframe_With_Originating_Host_Cookie_Name_And_No_Store(bool remote) {
        var factory = new WebAppFactory().WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

            var response = await client.GetAsync("/Connect/CheckSession");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("const COOKIE_NAME=\"schemata.opstate\";", html, StringComparison.Ordinal);
            var expectedDigest = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("code-client https://localhost"))).ToLowerInvariant();
            Assert.Contains($"\"{expectedDigest}\"", html, StringComparison.Ordinal);

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.check-session");
            }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Complete_Host_Ticket_Logout_Across_The_Boundary_And_Clear_Application_Cookie(bool remote, bool mirror) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var factory = new WebAppFactory()
            .WithEnvironment(mirror ? "Logout" : "LogoutNoSession")
            .WithWorkerEnvironment("Logout")
            .WithServices(services => {
                services.AddSingleton<TimeProvider>(clock);
                services.PostConfigure<SchemataAuthorizationOptions>(o => {
                    o.IdTokenLifetime = TimeSpan.FromHours(1);
                    o.PairwiseSalt    = "logout-test-pairwise-salt";
                });
            })
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });

            var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            var cookiePrefix = cookieOptions.Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            using (var loginForm = new FormUrlEncodedContent(new Dictionary<string, string> {
                       ["subject"] = "users/alice", ["sid"] = "sid-remote",
                   })) {
                using var login = await client.PostAsync("/test/login", loginForm);
                Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
                Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith(cookiePrefix, StringComparison.Ordinal));
            }

            using (var signedIn = JsonDocument.Parse(await client.GetStringAsync("/test/session"))) {
                Assert.Equal("users/alice", signedIn.RootElement.GetProperty("subject").GetString());
                Assert.Equal("sid-remote", signedIn.RootElement.GetProperty("session_id").GetString());
            }

            string idToken;
            using (var issued = await client.PostAsync("/test/issue", new StringContent(string.Empty))) {
                Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
                using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
                idToken = doc.RootElement.GetProperty("id_token").GetString()!;
            }

            using var logout = await client.GetAsync(
                "/Connect/EndSession?id_token_hint=" + Uri.EscapeDataString(idToken)
                + "&post_logout_redirect_uri=" + Uri.EscapeDataString("https://client.example/done")
                + "&state=bye");
            Assert.Equal(HttpStatusCode.Found, logout.StatusCode);
            Assert.Equal("https://client.example/done?state=bye", logout.Headers.Location!.OriginalString);
            Assert.Single(logout.Headers.GetValues("Set-Cookie"), value =>
                value.StartsWith(cookiePrefix, StringComparison.Ordinal)
                && value.Contains("expires=", StringComparison.OrdinalIgnoreCase));
            if (!mirror) {
                Assert.DoesNotContain(logout.Headers.GetValues("Set-Cookie"), value =>
                    value.StartsWith("schemata.opstate", StringComparison.Ordinal));
            }

            using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
            Assert.Equal(JsonValueKind.Null, session.RootElement.GetProperty("subject").ValueKind);

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.end-session");
            }
        });
    }

    private sealed class RejectPushedRequest(OAuthException error) : IPushedAuthorizeAdvisor<SchemataApplication>
    {
        public int Order => AdviceAuthorizeClientAndRedirect.DefaultOrder + 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, AuthorizeContext<SchemataApplication> authz, CancellationToken ct) =>
            throw error;
    }

    private sealed class WorkerAuthorizeProbe : IAuthorizeAdvisor<SchemataApplication>
    {
        public bool Called { get; private set; }
        public bool SawHttpContext { get; private set; }
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, AuthorizeContext<SchemataApplication> authz, CancellationToken ct = default) {
            Called         = true;
            SawHttpContext = ctx.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext is not null;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ChallengeAuthorizeAdvisor : IAuthorizeAdvisor<SchemataApplication>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, AuthorizeContext<SchemataApplication> authz, CancellationToken ct = default) {
            authz.Result = AuthorizationResult.Challenge(WebAppFactory.InteractionScheme);
            return Task.FromResult(AdviseResult.Handle);
        }
    }

    [Theory]
    [InlineData(false, ResponseModes.Query)]
    [InlineData(true, ResponseModes.Query)]
    [InlineData(false, ResponseModes.FormPost)]
    [InlineData(true, ResponseModes.FormPost)]
    public async Task Callback_Failure_Retains_Parameters_And_Clears_Browser_Mirror_Once(bool remote, string mode) {
        var factory = new WebAppFactory().WithAuthenticatedInteraction()
            .WithServices(services => {
                services.AddScoped<IAuthorizeAdvisor<SchemataApplication>, FailingBrowserAdvisor>();
                ReplaceResponseContext(services);
            }).WithWorkerServices(ReplaceResponseContext).WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
            client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
            client.DefaultRequestHeaders.Add("Cookie", "schemata.opstate=old-state; schemata.opstate.sid=prior-sid");
            using var response = await client.GetAsync(BrowserAuthorize("failure", mode));
            if (mode == ResponseModes.Query) {
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
                Assert.Equal("access_denied", query["error"]);
                Assert.Equal("denied", query["error_description"]);
                Assert.Equal("https://localhost/error", query["error_uri"]);
                Assert.Equal("failure", query["state"]);
                Assert.Equal("checked.salt", query["session_state"]);
            } else {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var html = await response.Content.ReadAsStringAsync();
                Assert.Contains("name=\"error\" value=\"access_denied\"", html, StringComparison.Ordinal);
                Assert.Contains("name=\"error_description\" value=\"denied\"", html, StringComparison.Ordinal);
                Assert.Contains("name=\"error_uri\" value=\"https://localhost/error\"", html, StringComparison.Ordinal);
                Assert.Contains("name=\"state\" value=\"failure\"", html, StringComparison.Ordinal);
                Assert.Contains("name=\"session_state\" value=\"checked.salt\"", html, StringComparison.Ordinal);
            }
            Assert.Single(response.Headers.GetValues("Set-Cookie"), value =>
                value.StartsWith("schemata.opstate.sid=", StringComparison.Ordinal)
             && value.Contains("expires=", StringComparison.OrdinalIgnoreCase));
        });
    }

    private static string BrowserAuthorize(string state, string mode) =>
        "/connect/authorize?client_id=code-client&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
        + $"&response_type=code&scope=openid&state={state}&response_mode={mode}"
        + $"&code_challenge={Challenge}&code_challenge_method=S256";

    private static void ReplaceResponseContext(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Scoped<IAuthorizationResponseContext, TestResponseContext>());

    private sealed class TestResponseContext : IAuthorizationResponseContext
    {
        public string? SessionState { get; set; }
    }

    private sealed class FailingBrowserAdvisor : IAuthorizeAdvisor<SchemataApplication>
    {
        public int Order => AdviceAuthorizeClientAndRedirect.DefaultOrder + 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, AuthorizeContext<SchemataApplication> authz, CancellationToken ct) {
            authz.Browser!.Mirror!.Clear("prior-sid", "users/u-1");
            authz.SessionState = "checked.salt";
            var error = Schemata.Authorization.Skeleton.Exceptions.OAuthException.FromDescription(OAuthErrors.AccessDenied, "denied");
            error.ErrorUri = "https://localhost/error";
            throw error;
        }
    }

    private sealed class TwoBrowserOpsAdvisor : IAuthorizeAdvisor<SchemataApplication>
    {
        private readonly AuthorizationResult _result = AuthorizationResult.Redirect("https://localhost/done");

        public bool ClearedBeforeReissue { get; private set; }
        public string? ReissuedSid { get; private set; }
        public int Order => AdviceAuthorizeClientAndRedirect.DefaultOrder + 1;

        public async Task<AdviseResult> AdviseAsync(AdviceContext ctx, AuthorizeContext<SchemataApplication> authz, CancellationToken ct = default) {
            if (authz.State == "two-ops") {
                var sessions = ctx.ServiceProvider.GetRequiredService<IOpSessionService>();
                var subject = authz.Principal?.FindFirstValue(Schemata.Abstractions.SchemataConstants.IdentityClaims.Subject);
                await sessions.InvalidateAsync(authz.Principal, subject, "prior-sid", ct, authz.Browser);
                ClearedBeforeReissue = await sessions.ResolveAsync(authz.Principal, subject, ct, authz.Browser) is null;
                ReissuedSid = await sessions.IssueAsync(authz.Principal, subject, ct, authz.Browser);
            }
            authz.Result = _result;
            return AdviseResult.Handle;
        }
    }

    private static async Task<int> CountPushedRequests(WebAppFactory factory) {
        await using var scope = factory.Services.CreateAsyncScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        return await db.Tokens.CountAsync(token => token.Type == TokenTypes.ParRequest);
    }

    [Fact]
    public async Task Enforce_Required_Par_And_Allow_Reuse_Until_The_Configured_Deadline() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new WebAppFactory().WithEnvironment("RequiredReusablePar")
            .WithServices(services => services.AddSingleton<TimeProvider>(clock));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var plain = await client.GetAsync(Authorize() + "&scope=openid");
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        Assert.Null(plain.Headers.Location);
        var plainError = await plain.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.InvalidRequest, plainError.GetProperty(Parameters.Error).GetString());

        using var pushed = await client.PostAsync(Endpoints.Par, new FormUrlEncodedContent(ParFields()));
        Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
        var payload = await pushed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(90, payload.GetProperty("expires_in").GetInt32());
        var uri = Assert.IsType<string>(payload.GetProperty(Parameters.RequestUri).GetString());
        var url = Endpoints.Authorize + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(uri);

        using var first = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Found, first.StatusCode);
        Assert.Equal("https://localhost/interact", first.Headers.Location?.GetLeftPart(UriPartial.Path));

        clock.Advance(TimeSpan.FromSeconds(89));
        using var replay = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Found, replay.StatusCode);
        Assert.Equal("https://localhost/interact", replay.Headers.Location?.GetLeftPart(UriPartial.Path));

        clock.Advance(TimeSpan.FromSeconds(1));
        using var expired = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Null(expired.Headers.Location);
        var expiredError = await expired.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.InvalidRequestUri, expiredError.GetProperty(Parameters.Error).GetString());
    }

    [Fact]
    public async Task Defer_Browser_Consent_Until_A_Pushed_Request_Is_Redeemed() {
        await using var factory = new WebAppFactory().WithAuthenticatedInteraction();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var fields = ParFields();
        fields[Parameters.Prompt] = PromptValues.None;

        using var pushed = await client.PostAsync(Endpoints.Par, new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Created, pushed.StatusCode);
        var payload = await pushed.Content.ReadFromJsonAsync<JsonElement>();
        var uri = Assert.IsType<string>(payload.GetProperty(Parameters.RequestUri).GetString());

        client.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);
        using var response = await client.GetAsync(Endpoints.Authorize
            + "?client_id=code-client&request_uri=" + Uri.EscapeDataString(uri));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var callback = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal("https://localhost/callback", callback.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(callback.Query);
        Assert.Equal(OAuthErrors.ConsentRequired, query[Parameters.Error]);
        Assert.Equal("xyz", query[Parameters.State]);
        Assert.Null(query[Parameters.Code]);
    }

    [Fact]
    public async Task Read_The_Configured_Op_State_Cookie_In_The_Real_Check_Session_Iframe() {
        await using var factory = new WebAppFactory().WithEnvironment("CustomSessionCookie");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(Endpoints.CheckSession);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("const COOKIE_NAME=\"custom.opstate\";", html, StringComparison.Ordinal);
        Assert.DoesNotContain("const COOKIE_NAME=\"schemata.opstate\";", html, StringComparison.Ordinal);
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
