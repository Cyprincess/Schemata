using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Quota.Foundation.Integration.Tests.Fixtures;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;
using Xunit;

namespace Schemata.Quota.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class QuotaPersistenceShould
{
    [Theory]
    [MemberData(nameof(QuotaExpiryShould.Providers), MemberType = typeof(QuotaExpiryShould))]
    public async Task Page_A_Large_Metric_Ledger_Without_Duplicates_Or_Boundary_Leaks(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider, configure: services => {
            services.AddSingleton<IRepositoryBuildQueryAdvisor<SchemataQuotaReservation>>(
                new Filter<SchemataQuotaReservation>(row => row.OperationId != "hidden-reservation"));
            services.AddSingleton<IRepositoryBuildQueryAdvisor<SchemataQuotaReservationItem>>(
                new Filter<SchemataQuotaReservationItem>(row => row.Amount != 99));
            services.AddSingleton<IRepositoryBuildQueryAdvisor<SchemataQuotaAccount>>(
                new Filter<SchemataQuotaAccount>(row => row.PolicyName != "hidden-account"));
            services.AddSingleton<IRepositoryBuildQueryAdvisor<SchemataQuotaLedgerEntry>>(
                new Filter<SchemataQuotaLedgerEntry>(row => row.OperationId != "hidden-ledger"));
        });
        await fixture.InitializeAsync();
        var now = fixture.Clock.GetUtcNow().UtcDateTime;
        var matching = new List<(Guid Uid, DateTime? CreateTime)>();
        using (var seed = fixture.CreateScope()) {
            var store = seed.ServiceProvider.GetRequiredService<IQuotaStore>();
            await using var transaction = store.Begin(IsolationLevel.Serializable);
            var account = await AddAccount("scope", "subject", "calls", "requests");
            var wrongMetric = await AddAccount("scope", "subject", "tokens", "requests");
            var otherScope = await AddAccount("other", "subject", "calls", "requests");
            var otherSubject = await AddAccount("scope", "other", "calls", "requests");
            var hiddenAccount = await AddAccount("scope", "subject", "calls", "hidden-account");
            for (var i = 1; i <= 1005; i++) {
                DateTime? stamp = i <= 3 ? null : now.AddSeconds(i / 3);
                var uid = await AddSettlement(account, $"visible-{i}",
                    new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(i / 256), (byte)(i % 256)), stamp);
                matching.Add((uid, stamp));
            }
            await AddSettlement(wrongMetric, "different-metric", Guid.NewGuid(), now.AddDays(1));
            await AddSettlement(otherScope, "wrong-scope", Guid.NewGuid(), now.AddDays(1));
            await AddSettlement(otherSubject, "wrong-subject", Guid.NewGuid(), now.AddDays(1));
            await AddSettlement(account, "hidden-reservation", Guid.NewGuid(), now.AddDays(1));
            await AddSettlement(account, "hidden-item", Guid.NewGuid(), now.AddDays(1), amount: 99);
            await AddSettlement(account, "hidden-ledger", Guid.NewGuid(), now.AddDays(1));
            await AddSettlement(hiddenAccount, "hidden-account", Guid.NewGuid(), now.AddDays(1));
            await transaction.CommitAsync();

            async Task<SchemataQuotaAccount> AddAccount(string scope, string subject, string metric, string policy) {
                var row = new SchemataQuotaAccount {
                    Scope = scope, Subject = subject, Metric = metric, PolicyName = policy, PolicyVersion = 1,
                    WindowStart = new DateTimeOffset(now),
                };
                await store.AddAccountAsync(row, default);
                return row;
            }

            async Task<Guid> AddSettlement(SchemataQuotaAccount row, string operationId, Guid uid, DateTime? stamp, int amount = 1) {
                var reservation = new SchemataQuotaReservation {
                    Scope = row.Scope, Subject = row.Subject, OperationId = operationId, State = QuotaReservationState.Committed,
                };
                var item = new SchemataQuotaReservationItem { AccountUid = row.Uid, Metric = row.Metric, Amount = amount };
                await store.AddReservationAsync(reservation, amount == 99 ? [item] : [item, new() {
                    AccountUid = row.Uid, Metric = row.Metric, Amount = 1,
                }], default);
                await store.AddLedgerEntriesAsync([new() {
                    Uid = uid, ReservationUid = reservation.Uid, AccountUid = row.Uid, Amount = amount,
                    OperationId = operationId, Kind = QuotaSettlementKind.Commit, CreateTime = stamp,
                }], default);
                return uid;
            }
        }

        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        var query = new QuotaLedgerQuery(new("scope"), new("subject"), new QuotaMetric("calls"), 199);
        var actual = new List<Guid>();
        for (var i = 0; i < 7; i++) {
            var page = await accounting.ListLedgerAsync(query);
            if (i == 6) {
                Assert.Empty(page);
                break;
            }
            Assert.Equal(Math.Min(199, matching.Count - actual.Count), page.Count);
            actual.AddRange(page.Select(row => row.Uid));
            var last = page[^1];
            query = query with { After = new(last.CreateTime, last.Uid) };
        }

        Assert.Equal(matching.OrderByDescending(row => row.CreateTime).ThenBy(row => row.Uid).Select(row => row.Uid), actual);
    }

    [Theory]
    [MemberData(nameof(QuotaExpiryShould.Providers), MemberType = typeof(QuotaExpiryShould))]
    public async Task Update_Only_The_Sliding_Segment_That_Changes(QuotaProvider provider) {
        var writes = new SegmentUpdates();
        await using var fixture = new QuotaProviderFixture(provider,
            configure: services => services.AddSingleton<IRepositoryUpdateAdvisor<SchemataQuotaSegment>>(writes));
        await fixture.InitializeAsync();
        var template = QuotaProviderFixture.Request("first", amount: 3, algorithm: QuotaConstants.Algorithms.SlidingWindow);
        var first = await fixture.ReserveAsync(template);
        var second = await fixture.ReserveAsync(template with { OperationId = "second" });
        var firstItem = Assert.Single((await fixture.ReservationAsync(first.Uid))!.Items);
        Assert.Empty(writes.Updates);

        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        var released = await accounting.ReleaseAsync(new(null, new("subject"), first.Uid));

        Assert.Equal(firstItem.Uid, Assert.Single(writes.Updates));
        Assert.Equal(3, Assert.Single(released.Accounts).Reserved);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(second.Uid))?.State);
    }

    [Theory]
    [MemberData(nameof(QuotaExpiryShould.Providers), MemberType = typeof(QuotaExpiryShould))]
    public async Task Persist_A_Custom_Algorithm_Transition_That_Mutates_Its_Segments_In_Place(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider, configure: services =>
            services.AddKeyedSingleton<IQuotaAlgorithm, InPlaceAlgorithm>("in-place"));
        await fixture.InitializeAsync();
        var request = QuotaProviderFixture.Request("first", amount: 10, algorithm: "in-place");
        var first = await fixture.ReserveAsync(request);

        using (var scope = fixture.CreateScope()) {
            var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
            var released = await accounting.ReleaseAsync(new(null, new("subject"), first.Uid));
            Assert.Equal(0, Assert.Single(released.Accounts).Reserved);
        }

        var next = await fixture.ReserveAsync(request with { OperationId = "next" });
        Assert.Equal(10, Assert.Single(next.Accounts).Reserved);
        Assert.Equal(QuotaReservationState.Released, (await fixture.ReservationAsync(first.Uid))?.State);
    }

    [Theory]
    [MemberData(nameof(QuotaExpiryShould.Providers), MemberType = typeof(QuotaExpiryShould))]
    public async Task Reuse_Accounting_For_Independent_Reservations_And_Settlements(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider, configure: services => {
            services.AddScoped<ReservationPermission>();
            services.AddScoped<IRepositoryAddAdvisor<SchemataQuotaReservation>, RequireReservationPermission>();
        });
        await fixture.InitializeAsync();
        using var scope = fixture.CreateScope();
        scope.ServiceProvider.GetRequiredService<ReservationPermission>().Granted = true;
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        var request = QuotaProviderFixture.Request("commit", amount: 3, limit: 5);
        var reserved = await accounting.ReserveAsync(request);
        var commit = new QuotaSettlementRequest(null, new("subject"), reserved.Uid);
        Assert.Equal(QuotaReservationState.Committed, (await accounting.CommitAsync(commit)).State);
        Assert.Equal(reserved.Uid, (await accounting.ReserveAsync(request)).Uid);
        Assert.Equal(QuotaReservationState.Committed, (await accounting.CommitAsync(commit)).State);

        var release = request with { OperationId = "release" };
        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.QuotaExceededException>(() => accounting.ReserveAsync(release).AsTask());
        release = QuotaProviderFixture.Request("release", amount: 2, limit: 5);
        var other = await accounting.ReserveAsync(release);
        var settlement = new QuotaSettlementRequest(null, new("subject"), other.Uid);
        Assert.Equal(QuotaReservationState.Released, (await accounting.ReleaseAsync(settlement)).State);
        Assert.Equal(QuotaReservationState.Released, (await accounting.ReserveAsync(release)).State);

        var balance = Assert.Single(await fixture.AccountsAsync());
        Assert.Equal(3, balance.Committed);
        Assert.Equal(0, balance.Reserved);
        Assert.Collection((await fixture.LedgerAsync()).OrderBy(row => row.Kind),
            row => {
                Assert.Equal(reserved.Uid, row.ReservationUid);
                Assert.Equal(QuotaSettlementKind.Commit, row.Kind);
                Assert.Equal(3, row.Amount);
            },
            row => {
                Assert.Equal(other.Uid, row.ReservationUid);
                Assert.Equal(QuotaSettlementKind.Release, row.Kind);
                Assert.Equal(2, row.Amount);
            });
    }

    [Theory]
    [InlineData(QuotaProvider.EntityFrameworkCore, false)]
    [InlineData(QuotaProvider.EntityFrameworkCore, true)]
    [InlineData(QuotaProvider.LinqToDb, false)]
    [InlineData(QuotaProvider.LinqToDb, true)]
    public async Task Ledger_Veto_Rolls_Back_All_Settlement_Writes(QuotaProvider provider, bool borrowed) {
        var veto = new RejectSecondAdd<SchemataQuotaLedgerEntry>();
        await using var fixture = new QuotaProviderFixture(provider, configure: services =>
            services.AddSingleton<IRepositoryAddAdvisor<SchemataQuotaLedgerEntry>>(veto));
        await fixture.InitializeAsync();
        var reservation = await fixture.ReserveAsync(MultiMetricRequest());
        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        var settle = new QuotaSettlementRequest(null, new("subject"), reservation.Uid);

        if (borrowed) {
            await using var transaction = scope.ServiceProvider.GetRequiredService<IRepository<SchemataQuotaAccount>>()
                .Begin(IsolationLevel.Unspecified);
            await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.FailedPreconditionException>(
                () => accounting.CommitAsync(settle, transaction).AsTask());
            await transaction.RollbackAsync();
        } else {
            await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.FailedPreconditionException>(
                () => accounting.CommitAsync(settle).AsTask());
        }

        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(reservation.Uid))?.State);
        Assert.Equal(new long[] { 2, 3 }, (await fixture.AccountsAsync()).OrderBy(row => row.Metric).Select(row => row.Reserved));
        Assert.All(await fixture.AccountsAsync(), row => Assert.Equal(0, row.Committed));
        Assert.Empty(await fixture.LedgerAsync());

        Assert.Equal(QuotaReservationState.Committed, (await accounting.CommitAsync(settle)).State);
        Assert.Equal(new long[] { 2, 3 }, (await fixture.LedgerAsync()).OrderBy(row => row.Amount).Select(row => row.Amount));
    }

    [Theory]
    [MemberData(nameof(QuotaExpiryShould.Providers), MemberType = typeof(QuotaExpiryShould))]
    public async Task Item_Veto_Rolls_Back_All_Reservation_Writes(QuotaProvider provider) {
        var veto = new RejectSecondAdd<SchemataQuotaReservationItem>();
        await using var fixture = new QuotaProviderFixture(provider, configure: services =>
            services.AddSingleton<IRepositoryAddAdvisor<SchemataQuotaReservationItem>>(veto));
        await fixture.InitializeAsync();
        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        var request = MultiMetricRequest();

        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.FailedPreconditionException>(
            () => accounting.ReserveAsync(request).AsTask());

        Assert.Empty(await fixture.AccountsAsync());
        Assert.Empty(await fixture.ReservationsAsync());
        Assert.Empty(await fixture.LedgerAsync());
        var items = scope.ServiceProvider.GetRequiredService<IRepository<SchemataQuotaReservationItem>>();
        var segments = scope.ServiceProvider.GetRequiredService<IRepository<SchemataQuotaSegment>>();
        Assert.Equal(0, await items.CountAsync<SchemataQuotaReservationItem>(null));
        Assert.Equal(0, await segments.CountAsync<SchemataQuotaSegment>(null));

        var retried = await accounting.ReserveAsync(request);
        var persisted = await fixture.ReservationAsync(retried.Uid);
        Assert.NotNull(persisted);
        Assert.Equal(new long[] { 2, 3 }, persisted.Items.OrderBy(item => item.Metric).Select(item => item.Amount));
    }

    [Fact]
    public async Task Use_Custom_Algorithm_Policy_And_Initial_Availability() {
        await using var fixture = new QuotaProviderFixture(QuotaProvider.EntityFrameworkCore,
            configure: services => services.AddKeyedSingleton<IQuotaAlgorithm, HalfLimitAlgorithm>("half"));
        await fixture.InitializeAsync();
        var policy = new QuotaPolicy("custom", 1, "half", 12, TimeSpan.Zero, 0);
        var request = QuotaProviderFixture.Request("operation") with { Charges = [new(policy, new("calls"), 1)] };

        await Assert.ThrowsAsync<InvalidArgumentException>(() => fixture.ReserveAsync(
            request with { Charges = [new(policy with { Limit = 11 }, new("calls"), 1)] }).AsTask());
        Assert.Empty(await fixture.AccountsAsync());
        Assert.Empty(await fixture.ReservationsAsync());

        var reserved = await fixture.ReserveAsync(request);

        Assert.Equal(5, Assert.Single(reserved.Accounts).Available);
        Assert.Equal(5, Assert.Single(await fixture.AccountsAsync()).Available);
        Assert.Equal(reserved.Uid, Assert.Single(await fixture.ReservationsAsync()).Uid);
    }

    private static QuotaReservationRequest MultiMetricRequest() {
        var request = QuotaProviderFixture.Request("multi", amount: 2, algorithm: QuotaConstants.Algorithms.SlidingWindow);
        return request with { Charges = [request.Charges[0], request.Charges[0] with { Metric = new("tokens"), Amount = 3 }] };
    }

    private sealed class ReservationPermission
    {
        public bool Granted { get; set; }
    }

    private sealed class RequireReservationPermission(ReservationPermission permission) : IRepositoryAddAdvisor<SchemataQuotaReservation>
    {
        public int Order => AdviceAddValidation.DefaultOrder + 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<SchemataQuotaReservation> repository,
            SchemataQuotaReservation entity, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(permission.Granted ? AdviseResult.Continue : AdviseResult.Block);
        }
    }

    private sealed class RejectSecondAdd<TEntity> : IRepositoryAddAdvisor<TEntity> where TEntity : class
    {
        private int _calls;
        public int Order => AdviceAddValidation.DefaultOrder + 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<TEntity> repository,
            TEntity entity, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(Interlocked.Increment(ref _calls) == 2 ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    private sealed class HalfLimitAlgorithm : IQuotaAlgorithm
    {
        public void ValidatePolicy(QuotaPolicy policy) {
            if (policy.Limit % 2 != 0) throw new InvalidArgumentException();
        }

        public long ComputeInitialAvailable(QuotaPolicy policy) => policy.Limit / 2;

        public QuotaDecision Evaluate(QuotaAlgorithmContext context) =>
            new(context.Account.Available >= context.Requested, context.Account.Committed, context.Requested,
                context.Account.Available - context.Requested, context.Now, null, context.Segments);

        public QuotaAccountTransition Settle(QuotaSettlementContext context) =>
            new(context.Account.Committed, 0, context.Account.Available + context.Amount, context.Now, context.Segments);
    }

    private sealed class InPlaceAlgorithm : IQuotaAlgorithm
    {
        public void ValidatePolicy(QuotaPolicy policy) {
            if (policy.Limit <= 0) throw new Schemata.Abstractions.Exceptions.InvalidArgumentException();
        }

        public long ComputeInitialAvailable(QuotaPolicy policy) => policy.Limit;

        public QuotaDecision Evaluate(QuotaAlgorithmContext context) {
            var reserved = context.Segments.Sum(row => row.Reserved) + context.Requested;
            return new(reserved <= context.Policy.Limit, 0, reserved, context.Policy.Limit - reserved, context.Now, null,
                [.. context.Segments, new() {
                    Uid = context.AllocationUid, AccountUid = context.Account.Uid, Reserved = context.Requested,
                    StartTime = context.Now, ExpireTime = context.Now.AddMinutes(1),
                }]);
        }

        public QuotaAccountTransition Settle(QuotaSettlementContext context) {
            var segment = context.Segments.Single(row => row.Uid == context.AllocationUid);
            segment.Reserved -= context.Amount;
            var reserved = context.Segments.Sum(row => row.Reserved);
            return new(0, reserved, context.Policy.Limit - reserved, context.Now, context.Segments);
        }
    }

    private sealed class Filter<TEntity>(Expression<Func<TEntity, bool>> predicate) : IRepositoryBuildQueryAdvisor<TEntity>
        where TEntity : class
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, QueryContainer<TEntity> container, CancellationToken ct) {
            container.ApplyModification(rows => rows.Where(predicate));
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class SegmentUpdates : IRepositoryUpdateAdvisor<SchemataQuotaSegment>
    {
        public List<Guid> Updates { get; } = [];
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<SchemataQuotaSegment> repository,
            SchemataQuotaSegment segment, MutationOptions options, CancellationToken ct) {
            Updates.Add(segment.Uid);
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
