using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class AdviceAuthorizeAutoApproveSignInShould
{
    private static (AdviceAuthorizeAutoApproveSignIn<SchemataApplication, SchemataAuthorization> advisor,
        Mock<IAuthorizationManager<SchemataAuthorization>> authzMgr) CreateAdvisor(
            IOpSessionService? sessions = null) {
        var opts = Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" });

        var authzMgr = new Mock<IAuthorizationManager<SchemataAuthorization>>();
        authzMgr.Setup(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SchemataAuthorization a, CancellationToken _) => {
                     a.Name = "auth-generated-name";
                     a.CanonicalName = "authorizations/auth-generated-name";
                     return a;
                 });

        return (new(opts, authzMgr.Object, sessions: sessions), authzMgr);
    }

    private static AuthorizeContext<SchemataApplication> CreateGrantedContext(string sid = "sess-1") {
        var claims = new List<Claim> { new(IdentityClaims.Subject, "users/u-1"), new("sid", sid) };
        return new() {
            Application     = new() {
                ClientId      = "app-1",
                Name          = "app-1",
                CanonicalName = "applications/app-1",
            },
            Request         = new() { Scope = "openid profile" },
            Principal       = new(new ClaimsIdentity(claims, "test")),
            ConsentDecision = ConsentDecision.Granted,
        };
    }

    [Fact]
    public async Task CreatesAuthorizationRecord_AndPropagatesAuthorizationName_WhenGranted() {
        var (advisor, authzMgr) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Handle, result);
        var authResult = Assert.IsType<AuthorizationResult>(authz.Result);
        Assert.Equal("authorizations/auth-generated-name", authResult!.Properties![Properties.AuthorizationName]);

        var invocation = Assert.Single(authzMgr.Invocations,
                                       i => i.Method.Name == nameof(IAuthorizationManager<>.CreateAsync));
        var captured = Assert.IsType<SchemataAuthorization>(invocation.Arguments[0]);
        Assert.Equal("applications/app-1", captured.Application);
        Assert.Equal("users/u-1", captured.Subject);
        Assert.Equal("openid profile", captured.Scopes);
        Assert.Equal(TokenStatuses.Valid, captured.Status);
    }

    [Fact]
    public async Task PropagatesSessionId_FromPrincipal() {
        var (advisor, _) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext(sid: "abc-session");

        await advisor.AdviseAsync(ctx, authz);

        var authResult = Assert.IsType<AuthorizationResult>(authz.Result);
        Assert.Equal("abc-session", authResult!.Properties![Properties.SessionId]);
    }

    [Fact]
    public async Task IssuesSession_WhenPrincipalLacksSid_AndSessionServicePresent() {
        var sessions = new Mock<IOpSessionService>();
        sessions.Setup(m => m.IssueAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), null))
                .ReturnsAsync("issued-sid");
        var (advisor, _) = CreateAdvisor(sessions: sessions.Object);
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();
        authz.Principal = new(new ClaimsIdentity([new(IdentityClaims.Subject, "users/u-1")], "test"));

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Handle, result);
        sessions.Verify(m => m.IssueAsync(authz.Principal, "users/u-1", It.IsAny<CancellationToken>(), null), Times.Once);
        var authResult = Assert.IsType<AuthorizationResult>(authz.Result);
        Assert.Equal("issued-sid", authResult!.Properties![Properties.SessionId]);
    }

    [Fact]
    public async Task SignsInWithoutSession_WhenNoSessionServiceRegistered() {
        var (advisor, _) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();
        authz.Principal = new(new ClaimsIdentity([new(IdentityClaims.Subject, "users/u-1")], "test"));

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Handle, result);
        var authResult = Assert.IsType<AuthorizationResult>(authz.Result);
        Assert.Null(authResult!.Properties![Properties.SessionId]);
    }

    [Fact]
    public async Task PassesThrough_WhenConsentNotGranted() {
        var (advisor, authzMgr) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();
        authz.ConsentDecision = ConsentDecision.Denied;

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Continue, result);
        authzMgr.Verify(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()),
                        Times.Never);
    }

    [Fact]
    public async Task PassesThrough_WhenReauthenticationRequired() {
        var (advisor, authzMgr) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();
        authz.RequireReauthentication = true;

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Continue, result);
        authzMgr.Verify(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()),
                        Times.Never);
    }

    [Fact]
    public async Task ContinuesToTheInteractionRedirect_WhenSubjectMissing() {
        var (advisor, authzMgr) = CreateAdvisor();
        var ctx   = new AdviceContext(null!);
        var authz = CreateGrantedContext();
        authz.Principal = new(new ClaimsIdentity("test"));

        var result = await advisor.AdviseAsync(ctx, authz);

        Assert.Equal(AdviseResult.Continue, result);
        authzMgr.Verify(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()),
                        Times.Never);
    }
}
