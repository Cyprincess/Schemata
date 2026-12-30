using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Filters;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Tests;
using Schemata.Common;
using Schemata.Core;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class SessionStateShould
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Publish_Session_State_And_A_Public_Opstate_Cookie_Only_With_A_Browser_Mirror(bool hasBrowser, bool hasMirror) {
        var http = new DefaultHttpContext();
        var sessionOptions = Options.Create(new SessionManagementOptions { OpStateCookieName = "opstate" });
        using var provider = new ServiceCollection().AddSingleton(sessionOptions)
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http })
            .AddSingleton(new BrowserCookieNames(string.Empty))
            .AddSingleton<SessionStateFormulator>()
            .BuildServiceProvider();
        http.RequestServices = provider;
        var sessions = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions()),
            [new OpSessionStore(new HttpContextAccessor { HttpContext = http }, sessionOptions)]);
        var advisor = new AdviceAuthorizeSessionState<SchemataApplication>(sessions, new());
        var browser = new BrowserSessionExecution(
            hasBrowser ? new BrowserSession(hasMirror ? new BrowserMirrorEvidence(null, null, null) : null) : null,
            hasBrowser && !hasMirror ? new HostTicketEvidence("users/alice", "sid-host") : null);
        var ctx = new AdviceContext(provider);
        var authz = new AuthorizeContext<SchemataApplication> {
            Browser      = hasBrowser ? browser : null,
            Application  = new() { ClientId = "client-1" },
            ResponseMode = AuthorizationConstants.ResponseModes.Query,
            Request      = new() {
                RedirectUri  = "https://client.example/callback?x=1",
                GrantProfile = AuthorizationConstants.GrantProfiles.OpenIdConnect,
            },
        };

        await advisor.AdviseAsync(ctx, authz);
        Assert.False(http.Response.Headers.ContainsKey("Set-Cookie"));
        await BrowserSessionHost.ApplyAsync(browser.Operations, http, CancellationToken.None);
        if (!hasMirror) {
            Assert.Null(authz.SessionState);
            Assert.Null(authz.Request.SessionStateSalt);
            Assert.False(http.Response.Headers.ContainsKey("Set-Cookie"));
            return;
        }

        Assert.Equal(AuthorizationConstants.ResponseModes.Query, authz.ResponseMode);
        var cookies = http.Response.Headers.SetCookie.Select(value => value?.ToString() ?? string.Empty).ToArray();
        var cookie  = Assert.Single(cookies, value => value?.StartsWith("opstate=", StringComparison.Ordinal) == true);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=none", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        // The initial context value serves same-request error callbacks from the opstate the
        // response cookie carries; the success callback recomputes it after sign-in.
        var opstate = cookie["opstate=".Length..].Split(';', 2)[0];
        var expected = new SessionStateFormulator().Build("client-1", "https://client.example", opstate, authz.Request.SessionStateSalt!);
        Assert.Equal(expected, authz.SessionState);
    }

    [Fact]
    public async Task Write_Separate_Public_Opstate_And_HttpOnly_Session_Cookies() {
        var http    = BrowserContext();
        var service = OpSessions(http);

        var principal = new ClaimsPrincipal(new ClaimsIdentity("cookie"));
        var sid       = await service.IssueAsync(principal, "user-1");

        Assert.False(string.IsNullOrWhiteSpace(sid));
        var cookies = http.Response.Headers.SetCookie.Select(value => value?.ToString() ?? string.Empty).ToArray();
        Assert.Equal(2, cookies.Length);
        var opstate = Assert.Single(cookies, value => value?.StartsWith("opstate=", StringComparison.Ordinal) == true);
        var sidCookie = Assert.Single(cookies, value => value?.StartsWith("opstate.sid=", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(sid, opstate, StringComparison.Ordinal);
        Assert.DoesNotContain("httponly", opstate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", opstate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=none", opstate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", sidCookie, StringComparison.OrdinalIgnoreCase);
        // The mirror cookie binds the sid to the subject it was persisted for.
        Assert.Contains($"opstate.sid={sid}", sidCookie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Avoid_SetCookie_Churn_When_The_Session_And_Cookies_Are_Unchanged() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-1; opstate.sid=sid-1|dXNlci0x";
        var service   = OpSessions(http);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("sid", "sid-1")], "cookie"));

        var sid = await service.IssueAsync(principal, "user-1");

        Assert.Equal("sid-1", sid);
        Assert.True(string.IsNullOrEmpty(http.Response.Headers.SetCookie));
    }

    [Fact]
    public async Task Terminate_Host_Session_Then_Rotate_Opstate_When_Invalidated() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-old; opstate.sid=sid-1";
        var host = new Mock<IOpSessionStore>();
        host.SetupGet(s => s.Order).Returns(0);
        var service = OpSessions(http, host.Object);

        await service.InvalidateAsync(null, "user-1", "sid-1");

        var cookies = http.Response.Headers.SetCookie.Select(value => value?.ToString() ?? string.Empty).ToArray();
        var opstate = Assert.Single(cookies, value => value?.StartsWith("opstate=", StringComparison.Ordinal) == true);
        var deletion = Assert.Single(cookies, value => value?.StartsWith("opstate.sid=", StringComparison.Ordinal) == true);
        Assert.DoesNotContain("opstate=state-old", opstate, StringComparison.Ordinal);
        Assert.Contains("opstate.sid=", deletion, StringComparison.Ordinal);
        Assert.Contains("expires=", deletion, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", deletion, StringComparison.OrdinalIgnoreCase);
        host.Verify(
            value => value.ClearAsync("sid-1", null, "user-1", It.IsAny<CancellationToken>(), null),
            Times.Once);
    }

    [Fact]
    public async Task Reconcile_A_Divergent_Browser_Mirror_To_The_Trusted_Host_Ticket() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-1; opstate.sid=sid-mirror";
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("sid", "sid-claim-1")], "cookie"));
        var service   = OpSessions(http);

        var sid = await service.IssueAsync(principal, "user-1");

        Assert.Equal("sid-claim-1", sid);
        Assert.Contains($"opstate.sid={sid}", http.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reuse_The_Browser_Mirror_For_The_Same_Authenticated_Subject() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-1; opstate.sid=sid-mirror|dXNlci0x";
        var service   = OpSessions(http);
        var principal = new ClaimsPrincipal(new ClaimsIdentity("cookie"));

        var sid = await service.IssueAsync(principal, "user-1");

        Assert.Equal("sid-mirror", sid);
    }

    [Fact]
    public async Task Not_Reuse_The_Browser_Mirror_Of_Another_Subject_On_An_Account_Switch() {
        var previous = "sid-old|" + Convert.ToBase64String(Encoding.UTF8.GetBytes("user-a"));
        var http     = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-1; opstate.sid=" + previous;
        var service   = OpSessions(http);
        var principal = new ClaimsPrincipal(new ClaimsIdentity("cookie"));

        // Account A's mirror is not account B's session: the switch mints a fresh observable
        // session instead of continuing A's identifier.
        var sid = await service.IssueAsync(principal, "user-b");

        Assert.Matches("^[0-9A-F]{32}$", sid);
        Assert.NotEqual("sid-old", sid);
    }

    [Fact]
    public async Task Aggregate_Clear_Failures_And_Clear_The_Remaining_Adapters() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-old; opstate.sid=sid-1";
        var failing = new ThrowingStore();
        var service = OpSessions(http, failing);

        var ex = await Record.ExceptionAsync(() => service.InvalidateAsync(null, "user-1", "sid-1"));

        var aggregate = Assert.IsType<AggregateException>(ex);
        Assert.IsType<InvalidOperationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.True(failing.Cleared);
        var deletion = http.Response.Headers.SetCookie.ToString();
        Assert.Contains("opstate.sid=", deletion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_Reuse_The_Incoming_Cookie_After_The_Same_Request_Cleared_It() {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-old; opstate.sid=sid-1|dXNlci0x";
        var service = OpSessions(http);

        var principal = new ClaimsPrincipal(new ClaimsIdentity("cookie"));
        Assert.Equal("sid-1", await service.ResolveAsync(principal, "user-1"));

        await service.InvalidateAsync(null, "user-1", "sid-1");

        var sid = await service.IssueAsync(principal, "user-1");

        Assert.Matches("^[0-9A-F]{32}$", sid);
        Assert.NotEqual("sid-1", sid);
        Assert.Contains($"opstate.sid={sid}", http.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sid-1")]
    [InlineData("sid-1|dXNlci0x")]
    public async Task Not_Establish_A_Session_Anonymously_After_Clearing_The_Incoming_Cookie(string incoming) {
        var http = BrowserContext();
        http.Request.Headers.Cookie = "opstate=state-old; opstate.sid=" + incoming;
        var service = OpSessions(http);

        await service.InvalidateAsync(null, "user-1", "sid-1");
        var clearedCookies = http.Response.Headers.SetCookie.ToArray();
        var deletion = Assert.Single(clearedCookies, value => value?.StartsWith("opstate.sid=", StringComparison.Ordinal) == true);
        Assert.StartsWith("opstate.sid=;", deletion, StringComparison.Ordinal);

        Assert.Null(await service.IssueAsync(null, "user-1"));
        Assert.Equal(clearedCookies, http.Response.Headers.SetCookie.ToArray());
    }

    private sealed class ThrowingStore : IOpSessionStore
    {
        public bool Cleared { get; private set; }

        public int Order => 50;

        public Task<OpSessionEvidence?> ReadAsync(ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.FromResult<OpSessionEvidence?>(null);
        }

        public Task<LogoutSessionEvidence?> ReadLogoutAsync(
            LogoutSessionTarget target, ClaimsPrincipal? principal, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.FromResult<LogoutSessionEvidence?>(null);
        }

        public Task PersistAsync(string sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.CompletedTask;
        }

        public Task ClearAsync(string? sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            Cleared = true;
            throw new InvalidOperationException("clear failed");
        }
    }

    [Fact]
    public async Task Mint_Only_Under_An_Authenticated_Basis_When_The_Browser_Channel_Has_No_Request() {
        var service = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions()),
            [new OpSessionStore(new HttpContextAccessor(), Options.Create(new SessionManagementOptions()))]);

        var anonymous = await service.IssueAsync(null, "user-1");
        Assert.Null(anonymous);

        var principal = new ClaimsPrincipal(new ClaimsIdentity("cookie"));
        var sid       = await service.IssueAsync(principal, "user-1");
        Assert.Matches("^[0-9A-F]{32}$", sid);
    }

    [Fact]
    public async Task Carry_Session_State_Into_A_Successful_Authorization_Callback() {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = "opstate=state-1";
        using var provider = SessionStateProvider(http);
        var       options  = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var       tokens   = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.FindByClientIdAsync("client-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataApplication { ClientId = "client-1", CanonicalName = "applications/client-1" });
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            TestSecurityKeys.CreateTokenService(options),
            apps.Object,
            tokens.Object,
            provider);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new(AuthorizationConstants.Claims.ClientId, "client-1"),
        ], "grant"));

        var response = await service.IssueAsync(principal, new Dictionary<string, string?> {
            [AuthorizationConstants.Properties.ResponseType]     = AuthorizationConstants.ResponseTypes.Code,
            [AuthorizationConstants.Properties.RedirectUri]      = "https://client.example/callback",
            [AuthorizationConstants.Properties.ResponseMode]     = AuthorizationConstants.ResponseModes.Query,
            [AuthorizationConstants.Properties.Scope]            = AuthorizationConstants.Scopes.OpenId,
            [AuthorizationConstants.Properties.GrantProfile]     = AuthorizationConstants.GrantProfiles.OpenIdConnect,
            [AuthorizationConstants.Properties.SessionStateSalt] = "0011223344556677",
        }, AuthorizationSignInResponseKind.Callback);

        var expected = new SessionStateFormulator().Build(
            "client-1", "https://client.example", "state-1", "0011223344556677");
        Assert.NotNull(response.Callback);
        Assert.Equal(expected, response.Callback.Parameters[AuthorizationConstants.Parameters.SessionState]);
        Assert.False(string.IsNullOrWhiteSpace(response.Callback.Parameters[AuthorizationConstants.Parameters.Code]));
        // The recomputed value replaces the request-local value for error callbacks.
        Assert.Equal(expected, provider.GetRequiredService<IAuthorizationResponseContext>().SessionState);
    }

    [Fact]
    public async Task Recompute_From_The_Final_Opstate_After_Sign_In() {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = "opstate=state-pre-login";
        using var provider = SessionStateProvider(http);
        var       options  = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var       tokens   = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.FindByClientIdAsync("client-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataApplication { ClientId = "client-1", CanonicalName = "applications/client-1" });
        string? rotated  = null;
        var     sessions = new Mock<IOpSessionService>();
        sessions.Setup(s => s.IssueAsync(
                           It.IsAny<ClaimsPrincipal>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), null))
                .ReturnsAsync(() => {
                     rotated = OpState.Rotate(http, "opstate");
                     return "sid-1";
                 });
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            TestSecurityKeys.CreateTokenService(options),
            apps.Object,
            tokens.Object,
            provider,
            sessions: sessions.Object);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new(AuthorizationConstants.Claims.ClientId, "client-1"),
        ], "grant"));

        var response = await service.IssueAsync(principal, new Dictionary<string, string?> {
            [AuthorizationConstants.Properties.ResponseType]     = AuthorizationConstants.ResponseTypes.Code,
            [AuthorizationConstants.Properties.RedirectUri]      = "https://client.example/callback",
            [AuthorizationConstants.Properties.ResponseMode]     = AuthorizationConstants.ResponseModes.Query,
            [AuthorizationConstants.Properties.Scope]            = AuthorizationConstants.Scopes.OpenId,
            [AuthorizationConstants.Properties.GrantProfile]     = AuthorizationConstants.GrantProfiles.OpenIdConnect,
            [AuthorizationConstants.Properties.SessionStateSalt] = "0011223344556677",
        }, AuthorizationSignInResponseKind.Callback);

        Assert.NotNull(rotated);
        Assert.NotEqual("state-pre-login", rotated);
        var preLogin = new SessionStateFormulator().Build(
            "client-1", "https://client.example", "state-pre-login", "0011223344556677");
        var expected = new SessionStateFormulator().Build(
            "client-1", "https://client.example", rotated!, "0011223344556677");
        Assert.NotNull(response.Callback);
        Assert.Equal(expected, response.Callback.Parameters[AuthorizationConstants.Parameters.SessionState]);
        Assert.NotEqual(preLogin, response.Callback.Parameters[AuthorizationConstants.Parameters.SessionState]);
    }

    [Fact]
    public async Task Omit_Session_State_For_An_Oauth_Callback() {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = "opstate=state-1";
        using var provider = SessionStateProvider(http);
        var       options  = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var       tokens   = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.FindByClientIdAsync("client-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataApplication { ClientId = "client-1", CanonicalName = "applications/client-1" });
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            TestSecurityKeys.CreateTokenService(options),
            apps.Object,
            tokens.Object,
            provider);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new(AuthorizationConstants.Claims.ClientId, "client-1"),
        ], "grant"));

        // An OAuth grant carries the salt property but publishes no session_state.
        var response = await service.IssueAsync(principal, new Dictionary<string, string?> {
            [AuthorizationConstants.Properties.ResponseType]     = AuthorizationConstants.ResponseTypes.Code,
            [AuthorizationConstants.Properties.RedirectUri]      = "https://client.example/callback",
            [AuthorizationConstants.Properties.ResponseMode]     = AuthorizationConstants.ResponseModes.Query,
            [AuthorizationConstants.Properties.Scope]            = "profile",
            [AuthorizationConstants.Properties.GrantProfile]     = AuthorizationConstants.GrantProfiles.OAuth,
            [AuthorizationConstants.Properties.SessionStateSalt] = "0011223344556677",
        }, AuthorizationSignInResponseKind.Callback);

        Assert.NotNull(response.Callback);
        Assert.False(response.Callback.Parameters.ContainsKey(AuthorizationConstants.Parameters.SessionState));
        Assert.Null(provider.GetRequiredService<IAuthorizationResponseContext>().SessionState);
        Assert.False(string.IsNullOrWhiteSpace(response.Callback.Parameters[AuthorizationConstants.Parameters.Code]));
    }

    private static ServiceProvider SessionStateProvider(DefaultHttpContext http) {
        var provider = new ServiceCollection()
                      .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http })
                      .AddSingleton(new SessionStateFormulator())
                      .AddScoped<IAuthorizationResponseContext, AuthorizationResponseContext>()
                      .AddSingleton(Options.Create(new SessionManagementOptions { OpStateCookieName = "opstate" }))
                      .AddSingleton(new BrowserCookieNames(string.Empty))
                      .BuildServiceProvider();
        http.RequestServices = provider;
        return provider;
    }


    private static DefaultHttpContext BrowserContext(string prefix = "") {
        return new DefaultHttpContext {
            RequestServices = new ServiceCollection()
                             .AddSingleton(new BrowserCookieNames(prefix))
                             .BuildServiceProvider(),
        };
    }

    private static DefaultOpSessionService<SchemataToken> OpSessions(DefaultHttpContext http, IOpSessionStore? extra = null) {
        var browser = new OpSessionStore(
            new HttpContextAccessor { HttpContext = http },
            Options.Create(new SessionManagementOptions { OpStateCookieName = "opstate" }));
        return new(
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }),
            extra is null ? [browser] : [extra, browser]);
    }
}
