using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Quota.Foundation;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;

namespace Schemata.Quota.Foundation.Integration.Tests;

public sealed class QuotaRequestContractsShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Quota_Preserves_Replay_Fingerprint_Denial_RetryInfo_And_Ledger_Across_Hosts(
        bool clientTransportFirst, bool workerTransportFirst
    ) {
        using var broker = new BrokerPair(serviceName: "quota-domain", autoForward: true);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var setupToken   = guard.Token;
        var hasScope     = true;
        var clock = new ControllableTime(BaseTime);

        using var workerDb = new SqliteConnection("Data Source=:memory:");
        using var clientDb = new SqliteConnection("Data Source=:memory:");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        var metric = new QuotaMetric("api.calls");
        var policy = new QuotaPolicy("standard", 1, QuotaConstants.Algorithms.FixedWindow, Limit: 5, Period: TimeSpan.FromMinutes(1), Burst: 5);

        void ConfigureQuota(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.AddDbContextFactory<QuotaDomainDbContext>(o => o
                .UseSqlite(isWorker ? workerDb : clientDb)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataQuotaAccount, EfCoreRepository<QuotaDomainDbContext, SchemataQuotaAccount>>();
            services.AddRepository<SchemataQuotaReservation, EfCoreRepository<QuotaDomainDbContext, SchemataQuotaReservation>>();
            services.AddRepository<SchemataQuotaReservationItem, EfCoreRepository<QuotaDomainDbContext, SchemataQuotaReservationItem>>();
            services.AddRepository<SchemataQuotaLedgerEntry, EfCoreRepository<QuotaDomainDbContext, SchemataQuotaLedgerEntry>>();
            services.AddRepository<SchemataQuotaSegment, EfCoreRepository<QuotaDomainDbContext, SchemataQuotaSegment>>();
            services.AddScoped<IUnitOfWork<QuotaDomainDbContext>, EfCoreUnitOfWork<QuotaDomainDbContext>>();

            services.AddSingleton<TimeProvider>(clock);
            var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
            builder.UseSecurity(options => options.PermissionClaimType = ClaimTypes.Role);
            builder.UseQuotaAccounting().WithAuthentication().WithAuthorization();
            builder.Invoke(services);
            services.AddQuotaPolicy(metric, policy);
            if (isWorker) {
                services.AddScoped<IQuotaScopeResolver>(_ => new ToggleQuotaScopeResolver(() => hasScope));
            }
        }

        var clientServices = new ServiceCollection();
        Configure(broker, clientServices, false, clientTransportFirst, services => ConfigureQuota(services, false));
        var workerServices = new ServiceCollection();
        Configure(broker, workerServices, true, workerTransportFirst, services => ConfigureQuota(services, true));

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<QuotaDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            await using var scope = clientRoot.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var alice  = Caller("alice", QuotaPolicies.Reserve, QuotaPolicies.Commit, QuotaPolicies.Ledger);
            var charge = new QuotaCharge(policy, metric, 3);

            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-anonymous", null, [charge], null), ct));
            Assert.Single(broker.Requests);
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-denied", null, [charge], null) { Principal = Caller("alice", QuotaPolicies.Ledger) }, ct));
            Assert.Equal(2, broker.Requests.Count);
            await using (var rejected = workerRoot.CreateAsyncScope()) {
                var database = rejected.ServiceProvider.GetRequiredService<QuotaDomainDbContext>();
                Assert.Empty(await database.Set<SchemataQuotaReservation>().ToArrayAsync(ct));
                Assert.Empty(await database.Set<SchemataQuotaAccount>().ToArrayAsync(ct));
                Assert.Empty(await database.Set<SchemataQuotaLedgerEntry>().ToArrayAsync(ct));
            }

            // 1. Reserve & idempotent replay with identical OperationId + fingerprint.
            var first = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("op-1", null, [charge], null) { Principal = alice }, ct);
            Assert.Equal(3, broker.Requests.Count);
            var replay = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                new("op-1", null, [charge], null) { Principal = alice }, ct);
            Assert.Equal(first.Uid, replay.Uid);
            Assert.Equal(QuotaReservationState.Pending, replay.State);

            // 2. Changed fingerprint for same OperationId rejected.
            await Assert.ThrowsAsync<AlreadyExistsException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-1", null, [new QuotaCharge(policy, metric, 4)], null) { Principal = alice }, ct));

            // 3. Capacity denial throws QuotaExceededException with RetryInfoDetail and does NOT debit quota.
            var denied = await Assert.ThrowsAsync<QuotaExceededException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-over", null, [new QuotaCharge(policy, metric, 3)], null) { Principal = alice }, ct));
            var retry = Assert.Single(denied.Details!.OfType<RetryInfoDetail>());
            Assert.Equal(TimeSpan.FromMinutes(1), retry.RetryDelay);

            // 4. Commit and verify ledger pagination.
            var committed = await dispatcher.SendAsync<CommitQuotaControlRequest, QuotaReservationView>(
                new(first.Uid) { Principal = alice }, ct);
            Assert.Equal(QuotaReservationState.Committed, committed.State);

            var ledger = await dispatcher.SendAsync<ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>(
                new(metric, 10, null) { Principal = alice }, ct);
            var entry = Assert.Single(ledger);
            Assert.Equal((first.Uid, "op-1", QuotaSettlementKind.Commit, 3L),
                (entry.ReservationUid, entry.OperationId, entry.Kind, entry.Amount));

            // 5. Missing scope resolver value fails explicitly.
            hasScope = false;
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(
                    new("op-noscope", null, [new QuotaCharge(policy, metric, 1)], null) { Principal = alice }, ct));
        });
    }

    private sealed class ToggleQuotaScopeResolver(Func<bool> enabled) : IQuotaScopeResolver
    {
        public ValueTask<QuotaScope> ResolveAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new QuotaScope(enabled() ? "tenant-1" : string.Empty));
    }

    private sealed class QuotaDomainDbContext(DbContextOptions<QuotaDomainDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataQuotaAccount>         Accounts         => Set<SchemataQuotaAccount>();
        public DbSet<SchemataQuotaReservation>     Reservations     => Set<SchemataQuotaReservation>();
        public DbSet<SchemataQuotaReservationItem> ReservationItems => Set<SchemataQuotaReservationItem>();
        public DbSet<SchemataQuotaLedgerEntry>     Ledger           => Set<SchemataQuotaLedgerEntry>();
        public DbSet<SchemataQuotaSegment>         Segments         => Set<SchemataQuotaSegment>();
    }
}
