using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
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
using Schemata.Quota.Foundation;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Xunit;

namespace Schemata.Quota.Tests;

[Trait("Layer", "Unit")]
public sealed class QuotaAuthorizationRegistrationShould
{
    [Fact]
    public void Register_Only_Selected_Security_Stage_Per_OptIn_Call() {
        var authOnly = new ServiceCollection();
        new SchemataQuotaBuilder(new(), authOnly).WithAuthentication();

        var reserveService = typeof(IRequestPipelineAdvisor<ReserveQuotaControlRequest, QuotaReservationView>);
        var authOnlyTypes = authOnly.Where(d => d.ServiceType == reserveService).Select(d => d.ImplementationType).ToArray();
        Assert.Contains(typeof(AuthenticationPipelineAdvisor<ReserveQuotaControlRequest, QuotaReservationView>), authOnlyTypes);
        Assert.DoesNotContain(typeof(QuotaControlAuthorizationAdvisor<SchemataQuotaReservation, ReserveQuotaControlRequest, QuotaReservationView>), authOnlyTypes);

        var authzOnly = new ServiceCollection();
        new SchemataQuotaBuilder(new(), authzOnly).WithAuthorization();

        var authzOnlyDescriptors = authzOnly.Where(d => d.ServiceType == reserveService).ToArray();
        Assert.Single(authzOnlyDescriptors);
        Assert.DoesNotContain(authzOnlyDescriptors, d => d.ImplementationType == typeof(AuthenticationPipelineAdvisor<ReserveQuotaControlRequest, QuotaReservationView>));
    }

    [Fact]
    public async Task Enforce_Authentication_And_Authorization_Only_When_Opted_In() {
        await using var unprotected = BuildProvider(withAuth: false, withAuthz: false);
        using (var scope = unprotected.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var view = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("op-unprotected", null, [], null), CancellationToken.None);
            Assert.Equal("op-unprotected", view.OperationId);
        }

        await using var authOnly = BuildProvider(withAuth: true, withAuthz: false);
        using (var scope = authOnly.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-anon", null, [], null), CancellationToken.None));
        }

        await using var protectedBoth = BuildProvider(withAuth: true, withAuthz: true);
        using (var scope = protectedBoth.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var deniedPrincipal = Principal("alice");
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-denied", null, [], null) { Principal = deniedPrincipal }, CancellationToken.None));

            var allowedPrincipal = Principal("alice", QuotaPolicies.Reserve);
            var view = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("op-allowed", null, [], null) { Principal = allowedPrincipal }, CancellationToken.None);
            Assert.Equal("op-allowed", view.OperationId);
        }
    }

    [Fact]
    public async Task Honor_Custom_Permission_Resolver_Matcher_And_Access_Provider() {
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(QuotaPolicies.Reserve, typeof(SchemataQuotaReservation)))
                .Returns("custom.quota.reserve");
        var matcher = new Mock<IPermissionMatcher>();
        matcher.Setup(m => m.IsMatch(It.IsAny<ClaimsPrincipal>(), "custom.quota.reserve"))
               .Returns(true);
        var access = new Mock<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>();
        access.Setup(a => a.HasAccessAsync(
                  null,
                  It.Is<AccessContext<ReserveQuotaControlRequest>>(c => c.Operation == QuotaPolicies.Reserve),
                  It.IsAny<ClaimsPrincipal?>(),
                  It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataQuotaReservation? _, AccessContext<ReserveQuotaControlRequest> ctx, ClaimsPrincipal? _, CancellationToken _) =>
                  ctx.Request?.OperationId == "allow-op" ? AccessDecision.Allowed : AccessDecision.Denied);

        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped(_ => matcher.Object);
            services.AddScoped<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>(_ => access.Object);
        });

        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var principal = Principal("alice", "custom.quota.reserve");

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("deny-op", null, [], null) { Principal = principal }, CancellationToken.None));

        var view = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
            new("allow-op", null, [], null) { Principal = principal }, CancellationToken.None);
        Assert.Equal("allow-op", view.OperationId);
    }

    [Fact]
    public async Task Custom_Access_Provider_Grants_Without_Static_Permission_Claim_And_Denial_Reports_Checked_Permission() {
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(QuotaPolicies.Reserve, typeof(SchemataQuotaReservation)))
                .Returns("tenant.quota.reserve");
        var access = new Mock<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>();
        access.Setup(a => a.HasAccessAsync(
                  null,
                  It.IsAny<AccessContext<ReserveQuotaControlRequest>>(),
                  It.IsAny<ClaimsPrincipal?>(),
                  It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataQuotaReservation? _, AccessContext<ReserveQuotaControlRequest> ctx, ClaimsPrincipal? _, CancellationToken _) =>
                  ctx.Request?.OperationId == "grant-without-claim" ? AccessDecision.Allowed : AccessDecision.Indeterminate);

        await using var provider = BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>(_ => access.Object);
        });

        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var noClaimsPrincipal = Principal("alice");

        var allowed = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
            new("grant-without-claim", null, [], null) { Principal = noClaimsPrincipal }, CancellationToken.None);
        Assert.Equal("grant-without-claim", allowed.OperationId);

        var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("fallback-to-matcher", null, [], null) { Principal = noClaimsPrincipal }, CancellationToken.None));
        Assert.NotNull(denied.Details);
        var info = Assert.Single(denied.Details.OfType<ResourceInfoDetail>());
        Assert.NotNull(info.Description);
        Assert.Contains("tenant.quota.reserve", info.Description, StringComparison.Ordinal);


    }

    private static ServiceProvider BuildProvider(

        bool withAuth,
        bool withAuthz,
        Action<IServiceCollection>? configure = null
    ) {
        var services = new ServiceCollection();
        services.AddLogging();
        var defaultResolver = new Mock<IPermissionResolver>();
        defaultResolver.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<Type>()))
                       .Returns((string op, Type _) => op);
        var defaultMatcher = new Mock<IPermissionMatcher>();
        defaultMatcher.Setup(m => m.IsMatch(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>()))
                      .Returns((ClaimsPrincipal p, string perm) => p.HasClaim("permission", perm));
        services.AddScoped(_ => defaultResolver.Object);
        services.AddScoped(_ => defaultMatcher.Object);

        services.AddScoped<IQuotaScopeResolver>(_ => new StaticScopeResolver());
        services.AddScoped<IQuotaSubjectResolver>(_ => new AnonymousOrSubResolver());

        var accounting = new Mock<IQuotaAccounting>();
        accounting.Setup(a => a.ReserveAsync(It.IsAny<QuotaReservationRequest>(), It.IsAny<Schemata.Entity.Repository.IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync((QuotaReservationRequest req, Schemata.Entity.Repository.IUnitOfWork? _, CancellationToken _) =>
                      new QuotaReservationView(Guid.NewGuid(), req.Scope ?? new QuotaScope("scope"), req.Subject, req.OperationId, QuotaReservationState.Pending, null, [], null));
        services.AddScoped(_ => accounting.Object);

        configure?.Invoke(services);
        services.AddSchemataQuotaAccounting();

        var builder = new SchemataQuotaBuilder(new(), services);
        if (withAuth) builder.WithAuthentication();
        if (withAuthz) builder.WithAuthorization();

        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal Principal(string subject, params string[] permissions) {
        var claims = new List<Claim> { new("sub", subject) };
        claims.AddRange(permissions.Select(p => new Claim("permission", p)));
        return new(new ClaimsIdentity(claims, "Test"));
    }

    private sealed class StaticScopeResolver : IQuotaScopeResolver
    {
        public ValueTask<QuotaScope> ResolveAsync(CancellationToken ct = default) => ValueTask.FromResult(new QuotaScope("scope"));
    }

    private sealed class AnonymousOrSubResolver : IQuotaSubjectResolver
    {
        public ValueTask<QuotaSubject> ResolveAsync(ClaimsPrincipal principal, string? requestedSubject, CancellationToken ct = default) =>
            ValueTask.FromResult(new QuotaSubject(principal.FindFirst("sub")?.Value ?? "anonymous"));
    }
}
