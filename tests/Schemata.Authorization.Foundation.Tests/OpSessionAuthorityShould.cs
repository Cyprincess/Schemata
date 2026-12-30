using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class OpSessionAuthorityShould
{
    [Fact]
    public async Task Delegate_Default_Session_Invalidation_To_The_Host_Terminator() {
        var host = new Mock<IOpSessionStore>();
        host.SetupGet(s => s.Order).Returns(0);
        var service = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()), [host.Object]);

        await service.InvalidateAsync(null, "user-1", "sid-1");

        host.Verify(value => value.ClearAsync("sid-1", null, "user-1", It.IsAny<CancellationToken>(), null), Times.Once);
    }

    [Fact]
    public async Task Not_Mint_A_Session_Identifier_For_An_Anonymous_Request() {
        var service = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()));

        // Issue #90: an anonymous request — no host ticket, no synthetic bearer — never
        // establishes an OP session.
        var sid = await service.IssueAsync(null, "user-1");

        Assert.Null(sid);
    }

    [Fact]
    public async Task Reject_Conflicting_Trusted_Session_Evidence() {
        var principal    = new ClaimsPrincipal(new ClaimsIdentity([new("sid", "sid-claim-1")], "cookie"));
        var continuation = new EvidenceStore(new("user-1", "sid-grant-1", OpSessionProvenance.Continuation));
        var service = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }), [continuation]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueAsync(principal, "user-1"));
    }

    [Fact]
    public async Task Reject_A_Caller_Subject_That_Conflicts_With_The_Verified_Host_Ticket() {
        var service   = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new("sid", "sid-claim-1"),
        ], IdentityConstants.ApplicationScheme));

        // The host ticket carries the signed-in subject, so a caller naming another subject is
        // a trusted-evidence conflict, not a session for the requested subject.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueAsync(principal, "user-2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(principal, "user-2"));

        var sid = await service.ResolveAsync(principal, "user-1");

        Assert.Equal("sid-claim-1", sid);
    }

    [Fact]
    public async Task Clear_The_Host_Session_Even_When_No_Identifier_Exists() {
        var host = new Mock<IOpSessionStore>();
        host.SetupGet(s => s.Order).Returns(0);
        var service = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()), [host.Object]);

        await service.InvalidateAsync(null, "user-1", null);

        host.Verify(value => value.ClearAsync(null, null, "user-1", It.IsAny<CancellationToken>(), null), Times.Once);
    }

    [Theory]
    [InlineData(SchemataAuthorizationSchemes.Bearer)]
    [InlineData(AuthorizationConstants.Schemes.Dpop)]
    public async Task Not_Treat_A_Token_Principal_Sid_As_Host_Ticket_Evidence(string scheme) {
        var service = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }),
            [new EvidenceStore(new("users/alice", "sid-store", OpSessionProvenance.HostTicket))]);
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([new("sid", "sid-principal")], scheme));

        var sid = await service.ResolveAsync(principal, "users/alice");

        Assert.Equal("sid-store", sid);
    }

    [Theory]
    [InlineData(SchemataAuthorizationSchemes.Bearer, null)]
    [InlineData(SchemataAuthorizationSchemes.Bearer, "synthetic-sid")]
    [InlineData("host-bearer", null)]
    [InlineData("host-bearer", "token-sid")]
    [InlineData(AuthorizationConstants.Schemes.Dpop, null)]
    [InlineData(AuthorizationConstants.Schemes.Dpop, "token-sid")]
    public async Task Token_Principals_Cannot_Establish_An_Op_Session_Under_A_Custom_Bearer_Scheme(string scheme, string? sid) {
        var store = new EvidenceStore(null);
        var service = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions { BearerScheme = "host-bearer", SessionIdClaimType = "sid" }),
            [store]);
        var identity = new ClaimsIdentity([new("sub", "users/alice")], scheme);
        if (sid is not null) identity.AddClaim(new("sid", sid));
        var principal = new ClaimsPrincipal(identity);

        Assert.Null(await service.ResolveAsync(principal, "users/alice"));
        Assert.Null(await service.IssueAsync(principal, "users/alice"));
        Assert.Null(store.Persisted);
    }

    [Fact]
    public async Task Genuine_Host_Ticket_Retains_Its_Sid_Under_A_Custom_Bearer_Scheme() {
        var store = new EvidenceStore(null);
        var service = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions { BearerScheme = "host-bearer", SessionIdClaimType = "sid" }),
            [store]);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "users/alice"), new("sid", "host-session")], "host-cookie"));

        Assert.Equal("host-session", await service.ResolveAsync(principal, "users/alice"));
        Assert.Equal("host-session", await service.IssueAsync(principal, "users/alice"));
        Assert.Equal("host-session", store.Persisted);
    }

    private sealed class EvidenceStore(OpSessionEvidence? evidence) : IOpSessionStore
    {
        public string? Persisted { get; private set; }

        public int Order => 0;

        public Task<OpSessionEvidence?> ReadAsync(ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.FromResult(evidence);
        }

        public Task<LogoutSessionEvidence?> ReadLogoutAsync(
            LogoutSessionTarget target, ClaimsPrincipal? principal, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.FromResult<LogoutSessionEvidence?>(null);
        }

        public Task PersistAsync(string sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            Persisted = sessionId;
            return Task.CompletedTask;
        }

        public Task ClearAsync(string? sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Prefer_The_Principal_Sid_Claim_Over_Minting_Without_A_Browser_Channel() {
        var service   = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("sid", "sid-claim-1")], "cookie"));

        var sid = await service.IssueAsync(principal, "user-1");

        Assert.Equal("sid-claim-1", sid);
    }

    [Fact]
    public async Task Aggregate_Logout_Evidence_In_Adapter_Order_And_Reject_Target_Conflicts() {
        var target = new LogoutSessionTarget("users/alice", "sid-a", "applications/client");
        var calls = new List<int>();
        var recent = new Mock<IOpSessionStore>();
        recent.SetupGet(s => s.Order).Returns(20);
        recent.Setup(s => s.ReadLogoutAsync(target, null, It.IsAny<CancellationToken>(), null))
            .Callback(() => calls.Add(20)).ReturnsAsync(new LogoutSessionEvidence(target, false, true));
        var current = new Mock<IOpSessionStore>();
        current.SetupGet(s => s.Order).Returns(10);
        current.Setup(s => s.ReadLogoutAsync(target, null, It.IsAny<CancellationToken>(), null))
            .Callback(() => calls.Add(10)).ReturnsAsync(new LogoutSessionEvidence(target, true, false));
        var service = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()), [recent.Object, current.Object]);
        Assert.Equal(new LogoutSessionEvidence(target, true, true), await service.ResolveLogoutAsync(target, null));
        Assert.Equal(new[] { 10, 20 }, calls);
        recent.Setup(s => s.ReadLogoutAsync(target, null, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new LogoutSessionEvidence(target with { SessionId = "sid-other" }, false, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveLogoutAsync(target, null));
    }

    [Fact]
    public async Task Propagate_Logout_Evidence_Failure_Without_Persist_Or_Clear() {
        var store = new Mock<IOpSessionStore>(MockBehavior.Strict);
        store.SetupGet(s => s.Order).Returns(0);
        var target = new LogoutSessionTarget("users/alice", "sid-a", "applications/client");
        var failure = new InvalidOperationException("session unavailable");
        store.Setup(s => s.ReadLogoutAsync(target, null, It.IsAny<CancellationToken>(), null)).ThrowsAsync(failure);
        var service = new DefaultOpSessionService<SchemataToken>(Options.Create(new SchemataAuthorizationOptions()), [store.Object]);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveLogoutAsync(target, null)));
    }
}
