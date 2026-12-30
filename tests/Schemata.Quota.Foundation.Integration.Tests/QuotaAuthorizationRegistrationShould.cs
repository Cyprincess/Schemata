using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Quota.Foundation;
using Schemata.Quota.Foundation.Integration.Tests.Fixtures;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Xunit;

namespace Schemata.Quota.Foundation.Integration.Tests;

public sealed class QuotaAuthorizationRegistrationShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Apply_Only_The_Opted_In_Security_Stage() {
        await using var authOnly = await BuildProvider(withAuth: true, withAuthz: false);
        Assert.Equal("no-permission", (await ReserveAsync(authOnly, "no-permission", Principal("alice"))).OperationId);
        Assert.Equal("no-permission", Assert.Single(await authOnly.ReservationsAsync()).OperationId);

        await using var authzOnly = await BuildProvider(withAuth: false, withAuthz: true);
        await Assert.ThrowsAsync<PermissionDeniedException>(() => ReserveAsync(authzOnly, "anonymous"));
        Assert.Equal("authorized", (await ReserveAsync(authzOnly, "authorized", Principal("alice", QuotaPolicies.Reserve))).OperationId);
        Assert.Equal("authorized", Assert.Single(await authzOnly.ReservationsAsync()).OperationId);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Enforce_Authentication_And_Authorization_Only_When_Opted_In() {
        await using var unprotected = await BuildProvider(withAuth: false, withAuthz: false);
        Assert.Equal("op-unprotected", (await ReserveAsync(unprotected, "op-unprotected")).OperationId);
        Assert.Equal("op-unprotected", Assert.Single(await unprotected.ReservationsAsync()).OperationId);

        await using var authOnly = await BuildProvider(withAuth: true, withAuthz: false);
        await Assert.ThrowsAsync<UnauthenticatedException>(() => ReserveAsync(authOnly, "op-anon"));
        Assert.Empty(await authOnly.ReservationsAsync());

        await using var protectedBoth = await BuildProvider(withAuth: true, withAuthz: true);
        await Assert.ThrowsAsync<PermissionDeniedException>(() => ReserveAsync(protectedBoth, "op-denied", Principal("alice")));
        var view = await ReserveAsync(protectedBoth, "op-allowed", Principal("alice", QuotaPolicies.Reserve));
        Assert.Equal("op-allowed", view.OperationId);
        Assert.Equal(view.Uid, Assert.Single(await protectedBoth.ReservationsAsync()).Uid);
    }

    [Fact]
    [Trait("Layer", "Integration")]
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

        await using var provider = await BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped(_ => matcher.Object);
            services.AddScoped<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>(_ => access.Object);
        });

        var principal = Principal("alice", "custom.quota.reserve");
        await Assert.ThrowsAsync<PermissionDeniedException>(() => ReserveAsync(provider, "deny-op", principal));

        var view = await ReserveAsync(provider, "allow-op", principal);
        Assert.Equal("allow-op", view.OperationId);
        Assert.Equal(view.Uid, Assert.Single(await provider.ReservationsAsync()).Uid);
        matcher.Verify(m => m.IsMatch(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Respect_An_Explicit_Entity_Qualified_Permission() {
        const string permission = "schemata-quota-reservation.quota.reserve";
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(QuotaPolicies.Reserve, typeof(SchemataQuotaReservation))).Returns(permission);

        await using var provider = await BuildProvider(withAuth: true, withAuthz: true, services => services.AddScoped(_ => resolver.Object));
        var accepted = await ReserveAsync(provider, "explicit", Principal("alice", permission));
        Assert.Equal("explicit", accepted.OperationId);

        var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            ReserveAsync(provider, "default", Principal("alice", QuotaPolicies.Reserve)));
        Assert.Equal(accepted.Uid, Assert.Single(await provider.ReservationsAsync()).Uid);
        Assert.NotNull(denied.Details);
        var info = Assert.Single(denied.Details.OfType<ResourceInfoDetail>());
        Assert.NotNull(info.Description);
        Assert.Contains(permission, info.Description, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Layer", "Integration")]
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

        await using var provider = await BuildProvider(withAuth: true, withAuthz: true, services => {
            services.AddScoped(_ => resolver.Object);
            services.AddScoped<IAccessProvider<SchemataQuotaReservation, ReserveQuotaControlRequest>>(_ => access.Object);
        });

        var noClaimsPrincipal = Principal("alice");
        var allowed = await ReserveAsync(provider, "grant-without-claim", noClaimsPrincipal);
        Assert.Equal("grant-without-claim", allowed.OperationId);

        var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            ReserveAsync(provider, "fallback-to-matcher", noClaimsPrincipal));
        Assert.Equal(allowed.Uid, Assert.Single(await provider.ReservationsAsync()).Uid);
        Assert.NotNull(denied.Details);
        var info = Assert.Single(denied.Details.OfType<ResourceInfoDetail>());
        Assert.NotNull(info.Description);
        Assert.Contains("tenant.quota.reserve", info.Description, StringComparison.Ordinal);


    }

    private static async Task<QuotaProviderFixture> BuildProvider(

        bool withAuth,
        bool withAuthz,
        Action<IServiceCollection>? configure = null
    ) {
        var fixture = new QuotaProviderFixture(QuotaProvider.EntityFrameworkCore, configure: services => {
            services.AddLogging();
            var resolver = new Mock<IPermissionResolver>();
            resolver.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<Type>()))
                    .Returns((string operation, Type _) => operation);
            var matcher = new Mock<IPermissionMatcher>();
            matcher.Setup(m => m.IsMatch(It.IsAny<ClaimsPrincipal>(), It.IsAny<string>()))
                   .Returns((ClaimsPrincipal principal, string permission) => principal.HasClaim("permission", permission));
            services.AddScoped(_ => resolver.Object);
            services.AddScoped(_ => matcher.Object);
            services.AddScoped<IQuotaSubjectResolver>(_ => new AnonymousOrSubResolver());

            configure?.Invoke(services);
            var builder = new SchemataQuotaBuilder(new(), services);
            if (withAuth) builder.WithAuthentication();
            if (withAuthz) builder.WithAuthorization();
        });
        try {
            await fixture.InitializeAsync();
            return fixture;
        } catch {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private static async Task<QuotaReservationView> ReserveAsync(
        QuotaProviderFixture fixture, string operation, ClaimsPrincipal? principal = null
    ) {
        using var scope = fixture.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var charges = QuotaProviderFixture.Request(operation).Charges;
        return await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
            new(operation, null, charges, null) { Principal = principal }, CancellationToken.None);
    }

    private static ClaimsPrincipal Principal(string subject, params string[] permissions) {
        var claims = new List<Claim> { new("sub", subject) };
        claims.AddRange(permissions.Select(p => new Claim("permission", p)));
        return new(new ClaimsIdentity(claims, "Test"));
    }

    private sealed class AnonymousOrSubResolver : IQuotaSubjectResolver
    {
        public ValueTask<QuotaSubject> ResolveAsync(ClaimsPrincipal principal, string? requestedSubject, CancellationToken ct = default) =>
            ValueTask.FromResult(new QuotaSubject(principal.FindFirst("sub")?.Value ?? "anonymous"));
    }
}
