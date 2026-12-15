using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Xunit;

namespace Schemata.Push.Tests;

[Trait("Layer", "Unit")]
public sealed class PushAuthorizationRegistrationShould
{
    [Fact]
    public void Register_Only_Selected_Security_Stage_Per_OptIn_Call() {
        var authOnly = new ServiceCollection();
        new SchemataPushBuilder(new(), authOnly).WithAuthentication();

        var sendService = typeof(IRequestPipelineAdvisor<SendPushControlRequest, ImmutableArray<TransportResult>>);
        var authOnlyTypes = authOnly.Where(d => d.ServiceType == sendService).Select(d => d.ImplementationType).ToArray();
        Assert.Contains(typeof(AuthenticationPipelineAdvisor<SendPushControlRequest, ImmutableArray<TransportResult>>), authOnlyTypes);
        Assert.DoesNotContain(typeof(PushControlAuthorizationAdvisor<SchemataPushSubscription, SendPushControlRequest, ImmutableArray<TransportResult>>), authOnlyTypes);

        var authzOnly = new ServiceCollection();
        new SchemataPushBuilder(new(), authzOnly).WithAuthorization();

        var authzOnlyDescriptors = authzOnly.Where(d => d.ServiceType == sendService).ToArray();
        Assert.Single(authzOnlyDescriptors);
        Assert.Equal(
            typeof(PushControlAuthorizationAdvisor<SchemataPushSubscription, SendPushControlRequest, ImmutableArray<TransportResult>>),
            authzOnlyDescriptors[0].ImplementationType);
    }

    [Fact]
    public async Task Enforce_Authentication_And_Authorization_Only_When_Opted_In() {
        using var doc = JsonDocument.Parse("{\"title\":\"hi\"}");

        await using var unprotected = BuildProvider(withAuth: false, withAuthz: false);
        using (var scope = unprotected.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var sent = await dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                new(null, doc.RootElement), CancellationToken.None);
            Assert.Single(sent);
        }

        await using var authOnly = BuildProvider(withAuth: true, withAuthz: false);
        using (var scope = authOnly.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                    new(null, doc.RootElement), CancellationToken.None));
        }

        await using var protectedBoth = BuildProvider(withAuth: true, withAuthz: true);
        using (var scope = protectedBoth.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                    new(Principal("alice"), doc.RootElement), CancellationToken.None));

            var sent = await dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                new(Principal("alice", PushPolicies.Send), doc.RootElement), CancellationToken.None);
            Assert.Single(sent);
        }
    }

    [Fact]
    public async Task Denied_Policy_Precedes_Owner_And_Invalid_Input_When_Opted_In() {
        var owners = new Mock<IPushOwnerResolver>(MockBehavior.Strict);
        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => owners.Object);
        });

        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var principal = Principal("alice");

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                new(principal, "", ""), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<ListPushControlRequest, IReadOnlyList<PushSubscriptionInfo>>(
                new(principal), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<DeletePushControlRequest, Abstractions.Unit>(
                new(principal, "", ""), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                new(principal, default, new("unknown")), CancellationToken.None));

        owners.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Custom_Access_Provider_Grants_Without_Static_Permission_Claim_And_Denial_Reports_Checked_Permission() {
        using var doc = JsonDocument.Parse("{\"title\":\"hi\"}");
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(PushPolicies.Send, typeof(SchemataPushSubscription)))
                .Returns("tenant.push.send");
        var access = new Mock<IAccessProvider<SchemataPushSubscription, SendPushControlRequest>>();
        access.Setup(a => a.HasAccessAsync(
                  null,
                  It.IsAny<AccessContext<SendPushControlRequest>>(),
                  It.IsAny<ClaimsPrincipal?>(),
                  It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataPushSubscription? _, AccessContext<SendPushControlRequest> ctx, ClaimsPrincipal? _, CancellationToken _) =>
                  ctx.Request?.Target?.Kind == "broadcast" ? AccessDecision.Allowed : AccessDecision.Indeterminate);

        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped<IAccessProvider<SchemataPushSubscription, SendPushControlRequest>>(_ => access.Object);
        });

        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var noClaims = Principal("alice");

        var sent = await dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
            new(noClaims, doc.RootElement, new("broadcast")), CancellationToken.None);
        Assert.Single(sent);

        var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<SendPushControlRequest, ImmutableArray<TransportResult>>(
                new(noClaims, doc.RootElement, new("topic", Topic: "news")), CancellationToken.None));
        Assert.NotNull(denied.Details);
        var info = Assert.Single(denied.Details.OfType<ResourceInfoDetail>());
        Assert.NotNull(info.Description);
        Assert.Contains("tenant.push.send", info.Description, StringComparison.Ordinal);
    }

    private static ServiceProvider BuildProvider(

        bool withAuth,
        bool withAuthz,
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

        var transport = new Mock<IPushTransport>();
        transport.SetupGet(t => t.Name).Returns("ok");
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushContext>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(TransportResult.Sent("ok"));
        services.AddSingleton(transport.Object);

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
}
