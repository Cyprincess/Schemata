using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushAuthorizationRegistrationShould
{
    private static readonly DateTimeOffset Now = new(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Enforce_Authentication_And_Authorization_Only_When_Opted_In() {
        var wire = ValidWire("broadcast");

        await using var unprotected = BuildProvider(withAuth: false, withAuthz: false);
        using (var scope = unprotected.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var sent       = Assert.IsType<PushExecuted>(await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
                new(null, wire, Now), CancellationToken.None));
            Assert.Single(sent.Report.Outcomes);
        }

        await using var authOnly = BuildProvider(withAuth: true, withAuthz: false);
        using (var scope = authOnly.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(null, wire, Now), CancellationToken.None));
            var sent = Assert.IsType<PushExecuted>(await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
                new(Principal("alice"), wire, Now), CancellationToken.None));
            Assert.Equal(TransportStatus.Accepted, Assert.Single(sent.Report.Outcomes).Result.Status);
        }

        await using var authzOnly = BuildProvider(withAuth: false, withAuthz: true);
        using (var scope = authzOnly.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(null, wire, Now), CancellationToken.None));
        }

        await using var protectedBoth = BuildProvider(withAuth: true, withAuthz: true);
        using (var scope = protectedBoth.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(Principal("alice"), wire, Now), CancellationToken.None));

            var sent = Assert.IsType<PushExecuted>(await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
                new(Principal("alice", PushPolicies.Send), wire, Now), CancellationToken.None));
            Assert.Single(sent.Report.Outcomes);
        }
    }

    [Fact]
    public async Task Denied_Policy_Precedes_Owner_And_Invalid_Input_When_Opted_In() {
        var owners = new Mock<IPushOwnerResolver>(MockBehavior.Strict);
        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => owners.Object);
        });

        using var scope      = provider.CreateScope();
        var       dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var       principal  = Principal("alice");

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                new(principal, "", ""), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                new(principal), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<DeletePushControlRequest, Unit>(
                new(principal, "pushSubscriptions/device", Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<SendPushControlRequest, PushResult>(
                new(principal, new SendPushWireRequest(), Now), CancellationToken.None));

        owners.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("tenant.push.send")]
    [InlineData("schemata-push-subscription.push.send")]
    public async Task Custom_Access_Provider_Grants_Without_Static_Permission_Claim_And_Denial_Reports_Checked_Permission(string permission) {
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(PushPolicies.Send, typeof(SchemataPushSubscription)))
                .Returns(permission);
        var access = new Mock<IAccessProvider<SchemataPushSubscription, SendPushControlRequest>>();
        access.Setup(a => a.HasAccessAsync(
                  null,
                  It.IsAny<AccessContext<SendPushControlRequest>>(),
                  It.IsAny<ClaimsPrincipal?>(),
                  It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataPushSubscription? _, AccessContext<SendPushControlRequest> ctx, ClaimsPrincipal? _, CancellationToken _) =>
                  ctx.Request?.Request?.Target?.Kind switch {
                      "broadcast" => AccessDecision.Allowed,
                      "channel" => AccessDecision.Denied,
                      _ => AccessDecision.Indeterminate,
                  });

        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped<IAccessProvider<SchemataPushSubscription, SendPushControlRequest>>(_ => access.Object);
        });

        using var scope      = provider.CreateScope();
        var       dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var       noClaims   = Principal("alice");

        var sent = Assert.IsType<PushExecuted>(await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
            new(noClaims, ValidWire("broadcast"), Now), CancellationToken.None));
        Assert.Single(sent.Report.Outcomes);

        var topic = ValidWire("topic", "news");
        var permitted = Assert.IsType<PushExecuted>(await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
            new(Principal("alice", permission), topic, Now)));
        Assert.Single(permitted.Report.Outcomes);

        await Reject(noClaims, topic);
        await Reject(Principal("alice", PushPolicies.Send), topic);
        var channel = ValidWire("channel");
        channel.Target = new("channel", Channel: "news");
        await Reject(Principal("alice", permission), channel);

        async Task Reject(ClaimsPrincipal principal, SendPushWireRequest wire) {
            var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(principal, wire, Now)));
            Assert.NotNull(denied.Details);
            var info = Assert.Single(denied.Details.OfType<ResourceInfoDetail>());
            Assert.NotNull(info.Description);
            Assert.Contains(permission, info.Description, StringComparison.Ordinal);
        }
    }

    private static SendPushWireRequest ValidWire(string targetKind, string? topic = null) => new() {
        Id        = "auth-1",
        Mode      = "immediate",
        Content   = new(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"title\":\"hi\"}"u8.ToArray()),
        Target    = new(targetKind, Topic: topic),
    };

    private static ServiceProvider BuildProvider(
        bool                        withAuth,
        bool                        withAuthz,
        Action<IServiceCollection>? configure = null
    ) {
        var services = new ServiceCollection();
        services.AddLogging();
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<Type>()))
                .Returns((string op, Type _) => op);
        var matcher = new Mock<IPermissionMatcher>();
        matcher.Setup(m => m.IsMatch(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>()))
               .Returns((ClaimsPrincipal p, string perm) => p.HasClaim("permission", perm));
        services.AddScoped(_ => resolver.Object);
        services.AddScoped(_ => matcher.Object);

        var ep = new PushEndpoint("ok", "pushSubscriptions/authorized", Guid.NewGuid());
        var targets = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        targets.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), "ok", It.IsAny<CancellationToken>())).ReturnsAsync([ep]);
        targets.Setup(r => r.CheckAsync(ep, It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>())).ReturnsAsync((TransportStatus?)null);

        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));
        services.AddKeyedSingleton("ok", transport.Object);
        services.AddSingleton(targets.Object);
        var audience = new Mock<IPushAudiencePolicy>();
        audience.Setup(policy => policy.AuthorizeAsync(It.IsAny<SendPushRequest>(), It.IsAny<CancellationToken>())).Returns(ValueTask.CompletedTask);
        services.AddSingleton(audience.Object);
        services.AddKeyedSingleton<IPushControlPolicy>("ok", new AllowAllSendPolicy());

        configure?.Invoke(services);
        services.AddSchemataPush();

        var builder = new SchemataPushBuilder(new(), services);
        if (withAuth) builder.WithAuthentication();
        if (withAuthz) builder.WithAuthorization();

        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal Principal(string subject, params string[] permissions) {
        var claims = new List<Claim> { new("sub", subject) };
        claims.AddRange(permissions.Select(p => new Claim("permission", p)));
        return new(new ClaimsIdentity(claims, "Test"));
    }

    private sealed class AllowAllSendPolicy : IPushControlPolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }
}
