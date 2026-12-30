using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class OpLogoutServiceShould
{
    private static ClaimsPrincipal Principal() {
        return new(new ClaimsIdentity([
            new("sub", "user-1"),
            new("sid", "sid-1"),
        ], "cookies"));
    }


    [Fact]
    public async Task Discover_A_Custom_Notifier_Without_A_Scheduler() {
        var sent     = new List<BackChannelLogoutMessage>();
        var custom   = new CustomBackChannelNotifier(sent);
        var sessions = new Mock<IOpSessionService>();
        var tokens   = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.RetireParticipantsAsync("user-1", "sid-1", It.IsAny<CancellationToken>())).ReturnsAsync(1);

        await using var sp = new ServiceCollection()
            .AddSingleton<ILogoutNotifier>(custom)
            .BuildServiceProvider();

        // Discovery sees the custom notifier's capability without a scheduler.
        var discovery = new DiscoveryContext { Document = new() };
        var advisor   = new AdviceDiscoveryBackChannelLogout();
        await advisor.AdviseAsync(new AdviceContext(sp), discovery, CancellationToken.None);
        Assert.True(discovery.Document.BackchannelLogoutSupported);
        Assert.False(discovery.Document.BackchannelLogoutSessionSupported);

        // Logout dispatches via the custom notifier, invalidates the session, and retires participants.
        var service = new DefaultOpLogoutService<SchemataToken>(
            sessions.Object, tokens.Object, sp, NullLogger<DefaultOpLogoutService<SchemataToken>>.Instance);
        await service.LogoutAsync(Principal(), "user-1", "sid-1", new AdviceContext(sp), CancellationToken.None);

        Assert.Single(sent);
        sessions.Verify(s => s.InvalidateAsync(It.IsAny<ClaimsPrincipal>(), "user-1", "sid-1", It.IsAny<CancellationToken>(), null), Times.Once);
        tokens.Verify(t => t.RetireParticipantsAsync("user-1", "sid-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FrontChannel_Logout_And_Cleanup_Still_Run_When_BuiltIn_BackChannel_Lacks_Scheduler() {
        var sessions = new Mock<IOpSessionService>();
        var frontApp = new SchemataApplication {
            Uid                   = Guid.NewGuid(),
            ClientId              = "fc-client",
            CanonicalName         = "applications/fc-client",
            FrontChannelLogoutUri = "https://rp.example/fc-logout",
        };
        var frontTokens = new Mock<ITokenStore<SchemataToken>>();
        frontTokens.Setup(t => t.ListParticipantsAsync("user-1", "sid-1", It.IsAny<CancellationToken>()))
                   .ReturnsAsync([frontApp.CanonicalName]);
        frontTokens.Setup(t => t.RetireParticipantsAsync("user-1", "sid-1", It.IsAny<CancellationToken>()))
                   .ReturnsAsync(1);
        var frontApps = new Mock<IApplicationManager<SchemataApplication>>();
        frontApps.Setup(m => m.ListAsync(It.IsAny<Func<IQueryable<SchemataApplication>, IQueryable<SchemataApplication>>>(),
                                         It.IsAny<CancellationToken>()))
                 .Returns(Enumerate(frontApp));

        // Strict mocks prove BackChannelLogoutService performs zero queries when IScheduler is absent.
        var backTokens = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Strict);
        var backApps   = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);

        var authOptions = Options.Create(new SchemataAuthorizationOptions { Issuer = "https://issuer.example" });
        await using var sp = new ServiceCollection()
            .AddScoped<ILogoutNotifier>(p => new BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>(
                backApps.Object, backTokens.Object, p))
            .AddScoped<ILogoutNotifier>(_ => new FrontChannelLogoutService<SchemataApplication, SchemataToken>(
                frontApps.Object, frontTokens.Object, authOptions))
            .BuildServiceProvider();

        await using var scope = sp.CreateAsyncScope();
        var discovery = new DiscoveryContext { Document = new() };
        await new AdviceDiscoveryBackChannelLogout().AdviseAsync(new AdviceContext(scope.ServiceProvider), discovery, CancellationToken.None);
        Assert.Null(discovery.Document.BackchannelLogoutSupported);
        Assert.Null(discovery.Document.BackchannelLogoutSessionSupported);

        var service = new DefaultOpLogoutService<SchemataToken>(
            sessions.Object, frontTokens.Object, scope.ServiceProvider,
            NullLogger<DefaultOpLogoutService<SchemataToken>>.Instance);
        var result = await service.LogoutAsync(Principal(), "user-1", "sid-1", new AdviceContext(scope.ServiceProvider), CancellationToken.None);

        Assert.Equal("https://rp.example/fc-logout?iss=https%3A%2F%2Fissuer.example&sid=sid-1",
            Assert.Single(result.FrontChannelUris));
        sessions.Verify(s => s.InvalidateAsync(It.IsAny<ClaimsPrincipal>(), "user-1", "sid-1", It.IsAny<CancellationToken>(), null), Times.Once);
        frontTokens.Verify(t => t.RetireParticipantsAsync("user-1", "sid-1", It.IsAny<CancellationToken>()), Times.Once);
        backTokens.VerifyNoOtherCalls();
        backApps.VerifyNoOtherCalls();
    }

    private sealed class CustomBackChannelNotifier(List<BackChannelLogoutMessage> sent) : ILogoutNotifier, IBackChannelLogoutCapability
    {
        public ValueTask<BackChannelLogoutSupport> GetSupportAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new BackChannelLogoutSupport(Supported: true, SessionSupported: false));

        public Task<LogoutNotificationSnapshot> PrepareAsync(string? subject, string? session, CancellationToken ct = default) =>
            Task.FromResult(new LogoutNotificationSnapshot([], [new("https://custom.example/logout", "custom-rp", subject, null, SigningAlgorithms.RsaSha256)]));

        public Task DispatchAsync(LogoutNotificationSnapshot snapshot, AdviceContext parent, CancellationToken ct = default) {
            sent.AddRange(snapshot.BackChannelMessages);
            return Task.CompletedTask;
        }
    }

    private static async IAsyncEnumerable<SchemataApplication> Enumerate(params SchemataApplication[] apps) {
        foreach (var app in apps) {
            await Task.CompletedTask;
            yield return app;
        }
    }
}
