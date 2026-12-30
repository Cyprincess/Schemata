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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

using Schemata.Authorization.Tests;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class CallbackSessionStateShould
{
    [Fact]
    public async Task Publish_Callback_Session_State_From_The_Session_State_Advisor_Salt() {
        var http = new DefaultHttpContext();
        var sessionOptions = Options.Create(new SessionManagementOptions { OpStateCookieName = "opstate" });
        var sessions = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions()),
            [new OpSessionStore(new HttpContextAccessor { HttpContext = http }, sessionOptions)]);
        using var provider = new ServiceCollection()
                            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http })
                            .AddSingleton(new SessionStateFormulator())
                            .AddSingleton(new BrowserCookieNames(string.Empty))
                            .AddScoped<IAuthorizationResponseContext, AuthorizationResponseContext>()
                            .AddSingleton(sessionOptions)
                            .BuildServiceProvider();
        http.RequestServices = provider;
        var sessionState = new AdviceAuthorizeSessionState<SchemataApplication>(sessions, new());
        var browser = new BrowserSessionExecution(new BrowserSession(new BrowserMirrorEvidence(null, null, null)), null);
        var grants = new Mock<IAuthorizationManager<SchemataAuthorization>>();
        grants.Setup(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataAuthorization grant, CancellationToken _) => {
                  grant.CanonicalName = "authorizations/granted";
                  return grant;
              });
        var advisor = new AdviceAuthorizeAutoApproveSignIn<SchemataApplication, SchemataAuthorization>(
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }), grants.Object);
        var ctx = new AdviceContext(provider);
        const string redirect = "https://client.example/callback";
        var authz = new AuthorizeContext<SchemataApplication> {
            Application = new() { ClientId = "app-1", Name = "app-1", CanonicalName = "applications/app-1" },
            Browser = browser,
            Request = new() {
                Scope = "openid profile", RedirectUri = redirect, ResponseType = ResponseTypes.Code,
                GrantProfile = GrantProfiles.OpenIdConnect,
            },
            RedirectUri = redirect,
            ResponseMode = ResponseModes.Query,
            Principal = new(new ClaimsIdentity([new(IdentityClaims.Subject, "users/u-1"), new("sid", "sess-1")], "test")),
            ConsentDecision = ConsentDecision.Granted,
        };

        await sessionState.AdviseAsync(ctx, authz);
        var result = await advisor.AdviseAsync(ctx, authz);
        Assert.Equal(AdviseResult.Handle, result);
        Assert.NotNull(authz.Result);

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                        It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.FindByClientIdAsync("app-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataApplication { ClientId = "app-1", CanonicalName = "applications/app-1" });
        var options = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options), Options.Create(new JsonSerializerOptions()),
            TestSecurityKeys.CreateTokenService(options), apps.Object, tokens.Object, provider);

        await BrowserSessionHost.ApplyAsync(browser.Operations, http, CancellationToken.None);
        var issued = await service.IssueAsync(            authz.Result.Principal!, authz.Result.Properties, AuthorizationSignInResponseKind.Callback);

        // Independent oracle per OpenID Connect Session Management: base64url of SHA-256 over
        // "client_id origin op_browser_state salt", then "." and the salt.
        var opstate = http.Response.Headers.SetCookie
                          .Select(value => value?.ToString() ?? string.Empty)
                          .Last(value => value.StartsWith("opstate=", StringComparison.Ordinal))
                          ["opstate=".Length..].Split(';', 2)[0];
        var salt     = authz.Request.SessionStateSalt!;
        var digest   = SHA256.HashData(Encoding.UTF8.GetBytes($"app-1 https://client.example {opstate} {salt}"));
        var expected = $"{Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{salt}";
        Assert.NotNull(issued.Callback);
        Assert.Equal(expected, issued.Callback.Parameters[Parameters.SessionState]);
        Assert.False(string.IsNullOrWhiteSpace(issued.Callback.Parameters[Parameters.Code]));
        // The post-login OP state the user agent compares against carries the same value.
        Assert.Equal(expected, authz.SessionState);
        Assert.Equal(expected, provider.GetRequiredService<IAuthorizationResponseContext>().SessionState);


    }
}
