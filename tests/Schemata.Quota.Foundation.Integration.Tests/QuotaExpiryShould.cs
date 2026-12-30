using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Quota.Foundation.Jobs;
using Schemata.Quota.Foundation.Integration.Tests.Fixtures;
using Schemata.Quota.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Quota.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class QuotaExpiryShould
{
    public static TheoryData<QuotaProvider> Providers => new() { QuotaProvider.EntityFrameworkCore, QuotaProvider.LinqToDb };

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Settle_A_Reservation_Exactly_Once_When_Finalizers_Race(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var reserved = await fixture.ReserveAsync(QuotaProviderFixture.Request("race", amount: 2));

        var results = await Task.WhenAll(
            Capture(() => SettleAsync(fixture, reserved.Uid, QuotaSettlementKind.Commit)),
            Capture(() => SettleAsync(fixture, reserved.Uid, QuotaSettlementKind.Release)),
            Capture(() => SettleAsync(fixture, reserved.Uid, QuotaSettlementKind.Expire)));

        Assert.All(results, result => Assert.Null(result));
        var reservation = await fixture.ReservationAsync(reserved.Uid);
        Assert.NotNull(reservation);
        Assert.Contains(reservation.State, new[] { QuotaReservationState.Committed, QuotaReservationState.Released, QuotaReservationState.Expired });
        var ledger = Assert.Single(await fixture.LedgerAsync());
        Assert.Equal(reservation.Uid, ledger.ReservationUid);
        var account = Assert.Single(await fixture.AccountsAsync());
        if (reservation.State == QuotaReservationState.Committed) {
            Assert.Equal(2, account.Committed);
            Assert.Equal(0, account.Reserved);
        } else {
            Assert.Equal(0, account.Committed);
            Assert.Equal(0, account.Reserved);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Recover_Expired_Concurrency_Leases_Lazily_Without_A_Scheduler(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var expires = fixture.Clock.GetUtcNow().AddMinutes(1);
        var first = await fixture.ReserveAsync(QuotaProviderFixture.Request("abandoned", limit: 1,
            algorithm: QuotaConstants.Algorithms.Concurrency, expiresAt: expires));

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        var second = await fixture.ReserveAsync(QuotaProviderFixture.Request("replacement", limit: 1,
            algorithm: QuotaConstants.Algorithms.Concurrency, expiresAt: fixture.Clock.GetUtcNow().AddMinutes(1)));

        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(first.Uid))!.State);
        Assert.Equal(QuotaReservationState.Pending, second.State);
        var account = Assert.Single(await fixture.AccountsAsync());
        Assert.Equal(0, account.Committed);
        Assert.Equal(1, account.Reserved);
        Assert.Equal(QuotaSettlementKind.Expire, Assert.Single(await fixture.LedgerAsync()).Kind);
    }

    [Theory]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.Concurrency)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.Concurrency)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.SlidingWindow)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.SlidingWindow)]
    public async Task Accumulate_Adjacent_Expirations_And_Reserve_Only_In_The_Current_Boundary(QuotaProvider provider, string algorithm) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var expiry = fixture.Clock.GetUtcNow().AddSeconds(20);
        var template = QuotaProviderFixture.Request("first", amount: 4, algorithm: algorithm, expiresAt: expiry);
        var first = await fixture.ReserveAsync(template);
        var second = await fixture.ReserveAsync(template with { OperationId = "second" });
        var otherSubject = await fixture.ReserveAsync(template with { Subject = new("other") });
        var otherScope = await fixture.ReserveAsync(template with { Scope = new QuotaScope("other") });
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));

        var replacement = await fixture.ReserveAsync(QuotaProviderFixture.Request("replacement", amount: 10,
            algorithm: algorithm, expiresAt: fixture.Clock.GetUtcNow().AddMinutes(1)));

        Assert.Equal(10, Assert.Single(replacement.Accounts).Reserved);
        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(first.Uid))?.State);
        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(second.Uid))?.State);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(otherSubject.Uid))?.State);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(otherScope.Uid))?.State);
        var account = Assert.Single(await fixture.AccountsAsync(), row => row.Scope == "scope" && row.Subject == "subject");
        Assert.Equal(10, account.Reserved);
        Assert.Equal(0, account.Available);
        await SettleAsync(fixture, replacement.Uid, QuotaSettlementKind.Release);
        Assert.Equal(0, Assert.Single(await fixture.AccountsAsync(), row => row.Uid == account.Uid).Reserved);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Replay_An_Expired_Operation_Without_Charging_Or_Replaying_Expiry(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var request = QuotaProviderFixture.Request("lease", algorithm: QuotaConstants.Algorithms.Concurrency,
            expiresAt: fixture.Clock.GetUtcNow().AddSeconds(20));
        var reserved = await fixture.ReserveAsync(request);
        fixture.Clock.Advance(TimeSpan.FromSeconds(20));

        var expired = await fixture.ReserveAsync(request);
        var replay = await fixture.ReserveAsync(request);

        Assert.Equal(reserved.Uid, expired.Uid);
        Assert.Equal(expired.Uid, replay.Uid);
        Assert.Equal(QuotaReservationState.Expired, expired.State);
        Assert.Equal(QuotaReservationState.Expired, replay.State);
        Assert.Equal(0, Assert.Single(replay.Accounts).Reserved);
        Assert.Equal(expired.Uid, Assert.Single(await fixture.LedgerAsync()).ReservationUid);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    [Trait("Layer", "Integration")]
    public async Task Prioritize_An_Expired_Replay_Beyond_The_Lazy_Batch(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var expiresAt = fixture.Clock.GetUtcNow().AddSeconds(20);
        var leases = QuotaProviderFixture.Request("lease", algorithm: QuotaConstants.Algorithms.Concurrency,
            expiresAt: expiresAt, limit: 33);
        for (var i = 0; i < 32; i++) await fixture.ReserveAsync(leases with { OperationId = $"earlier-{i}" });
        var target = leases with { OperationId = "target", ExpiresAt = expiresAt.AddSeconds(1) };
        var reservation = await fixture.ReserveAsync(target);
        fixture.Clock.Advance(TimeSpan.FromSeconds(22));

        var replay = await fixture.ReserveAsync(target);

        Assert.Equal(reservation.Uid, replay.Uid);
        Assert.Equal(QuotaReservationState.Expired, replay.State);
        Assert.Equal(1, Assert.Single(replay.Accounts).Reserved);
        var ledger = await fixture.LedgerAsync();
        Assert.Equal(32, ledger.Count);
        Assert.Contains(ledger, entry => entry.ReservationUid == reservation.Uid && entry.Kind == QuotaSettlementKind.Expire);
    }

    [Theory]
    [InlineData(QuotaProvider.EntityFrameworkCore, false)]
    [InlineData(QuotaProvider.LinqToDb, false)]
    [InlineData(QuotaProvider.EntityFrameworkCore, true)]
    [InlineData(QuotaProvider.LinqToDb, true)]
    [Trait("Layer", "Integration")]
    public async Task Persist_Only_Expiry_Progress_When_A_Later_Charge_Is_Rejected(QuotaProvider provider, bool borrowed) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var now = fixture.Clock.GetUtcNow();
        var template = QuotaProviderFixture.Request("lease", limit: 33, algorithm: QuotaConstants.Algorithms.Concurrency,
            expiresAt: now.AddSeconds(20));
        for (var i = 0; i < 33; i++) await fixture.ReserveAsync(template with { OperationId = $"lease-{i}" });
        var existingPolicy = new QuotaPolicy("first", 1, QuotaConstants.Algorithms.SlidingWindow, 10, TimeSpan.FromMinutes(2), 10);
        await fixture.ReserveAsync(template with {
            OperationId = "existing", Charges = [new(existingPolicy, new("existing"), 1)], ExpiresAt = null,
        });
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        var request = template with {
            OperationId = "combined", ExpiresAt = now.AddMinutes(1),
            Charges = [
                new(existingPolicy, new("existing"), 2),
                new(existingPolicy with { Name = "new" }, new("new"), 1),
                template.Charges[0] with { Amount = 33 },
            ],
        };

        if (borrowed) {
            using var scope = fixture.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IQuotaStore>();
            var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
            await using var transaction = store.Begin(IsolationLevel.Serializable);
            await Assert.ThrowsAsync<QuotaExceededException>(() => accounting.ReserveAsync(request, transaction).AsTask());
            await transaction.CommitAsync();
        } else {
            await Assert.ThrowsAsync<QuotaExceededException>(() => fixture.ReserveAsync(request).AsTask());
        }

        Assert.Null(await fixture.ReservationAsync("combined"));
        var accounts = await fixture.AccountsAsync();
        Assert.Equal(2, accounts.Count);
        Assert.All(accounts, account => Assert.Equal(1, account.Reserved));
        Assert.Equal(32, (await fixture.LedgerAsync()).Count);

        var retry = await fixture.ReserveAsync(request);
        Assert.Equal(33, Assert.Single(retry.Accounts, view => view.Metric.Value == "calls").Reserved);
        Assert.Equal(3, Assert.Single(retry.Accounts, view => view.Metric.Value == "existing").Reserved);
        Assert.Equal(1, Assert.Single(retry.Accounts, view => view.Metric.Value == "new").Reserved);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    [Trait("Layer", "Integration")]
    public async Task Limit_Lazy_Expiry_And_Advance_An_Explicit_Sweep_Across_Batches(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var expiresAt = fixture.Clock.GetUtcNow().AddSeconds(20);
        var request = QuotaProviderFixture.Request("lease", algorithm: QuotaConstants.Algorithms.Concurrency,
            expiresAt: expiresAt, limit: 99);
        for (var i = 0; i < 66; i++) await fixture.ReserveAsync(request with { OperationId = $"lease-{i}" });
        var other = await fixture.ReserveAsync(request with { Subject = new("other") });
        fixture.Clock.Advance(TimeSpan.FromSeconds(20));

        var current = await fixture.ReserveAsync(request with {
            OperationId = "fresh", ExpiresAt = fixture.Clock.GetUtcNow().AddMinutes(1),
        });

        Assert.Equal(35, Assert.Single(current.Accounts).Reserved);
        Assert.Equal(32, (await fixture.LedgerAsync()).Count);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(other.Uid))?.State);

        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        Assert.Equal(35, await accounting.SweepExpiredAsync());
        Assert.Equal(0, await accounting.SweepExpiredAsync());
        Assert.Equal(66, (await fixture.LedgerAsync()).Select(row => row.ReservationUid).Distinct().Count());
        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(other.Uid))?.State);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(current.Uid))?.State);
        Assert.Equal(1, Assert.Single(await fixture.AccountsAsync(), row => row.Subject == "subject").Reserved);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    [Trait("Layer", "Integration")]
    public async Task Run_Targeted_And_Explicitly_Untargeted_Expiry_Jobs_Without_Defaulting_Invalid_Input(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var request = QuotaProviderFixture.Request("target", algorithm: QuotaConstants.Algorithms.Concurrency,
            expiresAt: fixture.Clock.GetUtcNow().AddSeconds(20));
        var targeted = await fixture.ReserveAsync(request);
        var untouched = await fixture.ReserveAsync(request with { OperationId = "untouched" });
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));

        using var scope = fixture.CreateScope();
        var advice = new Schemata.Abstractions.Advisors.AdviceContext(scope.ServiceProvider);
        var job = new QuotaExpiryJob(scope.ServiceProvider.GetRequiredService<IQuotaAccounting>());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await job.ExecuteAsync(new(), advice, default));
        var context = new JobContext { Variables = new Dictionary<string, string?> {
            [QuotaConstants.Jobs.ReservationUidVariable] = Guid.Empty.ToString(),
        } };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await job.ExecuteAsync(context, advice, default));
        Assert.Empty(await fixture.LedgerAsync());

        await job.ExecuteAsync(new() { Variables = new Dictionary<string, string?> {
            [QuotaConstants.Jobs.ReservationUidVariable] = targeted.Uid.ToString(),
        } }, advice, default);
        Assert.Equal(targeted.Uid, Assert.Single(await fixture.LedgerAsync()).ReservationUid);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(untouched.Uid))?.State);

        await job.ExecuteAsync(new() { Variables = new Dictionary<string, string?> {
            [QuotaConstants.Jobs.SweepVariable] = "true",
        } }, advice, default);
        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(untouched.Uid))?.State);
        Assert.Equal(2, (await fixture.LedgerAsync()).Count);
    }

    [Fact]
    public async Task Recover_Expiry_Through_A_Real_Scheduler_Trigger() {
        var completion = new TaskCompletionSource<JobContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new Mock<IJobLifecycleObserver>();
        observer.Setup(value => value.OnSucceededAsync(It.IsAny<SchemataJob>(), It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJob _, JobContext context, CancellationToken _) => {
                    completion.TrySetResult(context);
                    return Task.CompletedTask;
                });
        observer.Setup(value => value.OnFailedAsync(It.IsAny<SchemataJob>(), It.IsAny<JobContext>(), It.IsAny<Exception>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJob _, JobContext _, Exception failure, CancellationToken _) => {
                    completion.TrySetException(failure);
                    return Task.CompletedTask;
                });
        var time = new FakeTimeProvider();
        await using var fixture = new QuotaProviderFixture(QuotaProvider.EntityFrameworkCore, scheduling: true,
            configure: services => services.AddSingleton(observer.Object).AddSingleton<TimeProvider>(time));
        await fixture.InitializeAsync();
        var reserved = await fixture.ReserveAsync(QuotaProviderFixture.Request("scheduled", limit: 1,
            algorithm: QuotaConstants.Algorithms.Concurrency, expiresAt: time.GetUtcNow().AddMilliseconds(250)));
        time.Advance(TimeSpan.FromMinutes(1));

        var completed = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(reserved.Uid.ToString("n"), completed.Variables[QuotaConstants.Jobs.ReservationUidVariable]);
        Assert.Equal(QuotaReservationState.Expired, (await fixture.ReservationAsync(reserved.Uid))?.State);
        Assert.Equal(0, Assert.Single(await fixture.AccountsAsync()).Reserved);
        var ledger = Assert.Single(await fixture.LedgerAsync());
        Assert.Equal(reserved.Uid, ledger.ReservationUid);
        Assert.Equal(QuotaSettlementKind.Expire, ledger.Kind);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    [Trait("Layer", "Integration")]
    public async Task Schedule_Expiry_Only_After_Commit_With_Exact_Due_Time_Uid_No_Replay_And_Preserved_Reservation_On_Sink_Failure(
        QuotaProvider provider
    ) {
        var triggers   = new List<JobContext>();
        var failNext   = false;
        var scheduler  = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<QuotaExpiryJob>(
                     It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Returns((JobContext context, AdviceContext _, CancellationToken _) => {
                     triggers.Add(context);
                     if (failNext) {
                         failNext = false;
                         throw new InvalidOperationException("scheduler sink failed");
                     }

                     return Task.FromResult(new SchemataJobExecution { State = ExecutionState.Pending });
                 });

        await using var fixture = new QuotaProviderFixture(provider, configure: services => services.AddSingleton(scheduler.Object));
        await fixture.InitializeAsync();
        var expiry = fixture.Clock.GetUtcNow().AddMinutes(5);

        // 1. Rolled-back borrowed transaction never resolves or triggers the scheduler.
        using (var scope = fixture.CreateScope()) {
            var store      = scope.ServiceProvider.GetRequiredService<IQuotaStore>();
            var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
            await using var tx = store.Begin(IsolationLevel.Serializable);
            await accounting.ReserveAsync(QuotaProviderFixture.Request("rolled-back", expiresAt: expiry), tx);
            Assert.Empty(triggers);
            await tx.RollbackAsync();
        }
        Assert.Empty(triggers);
        Assert.Null(await fixture.ReservationAsync("rolled-back"));

        // 2. Committed reservation triggers once AFTER commit with exact UTC due time and persisted UID.
        var request  = QuotaProviderFixture.Request("committed", expiresAt: expiry);
        var reserved = await fixture.ReserveAsync(request);
        var trigger  = Assert.Single(triggers);
        Assert.Equal(expiry.UtcDateTime, trigger.StartTime);
        Assert.Equal(reserved.Uid.ToString("n"), trigger.Variables[QuotaConstants.Jobs.ReservationUidVariable]);

        // 3. Idempotent replay does NOT schedule a duplicate expiry trigger.
        var replay = await fixture.ReserveAsync(request);
        Assert.Equal(reserved.Uid, replay.Uid);
        Assert.Single(triggers);

        // 4. Deferred failure inside the commit sink surfaces without undoing the persisted reservation.
        failNext = true;
        var failingRequest = QuotaProviderFixture.Request("sink-failure", expiresAt: expiry);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ReserveAsync(failingRequest).AsTask());
        var persisted = await fixture.ReservationAsync("sink-failure");
        Assert.NotNull(persisted);
        Assert.Equal(QuotaReservationState.Pending, persisted.State);
        Assert.Equal(2, triggers.Count);
        Assert.Equal(persisted.Uid.ToString("n"), triggers[1].Variables[QuotaConstants.Jobs.ReservationUidVariable]);
    }

    [Theory]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Commit)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Commit)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Release)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Release)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Expire)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.FixedWindow, QuotaSettlementKind.Expire)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Commit)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Commit)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Release)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Release)]
    [InlineData(QuotaProvider.EntityFrameworkCore, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Expire)]
    [InlineData(QuotaProvider.LinqToDb, QuotaConstants.Algorithms.SlidingWindow, QuotaSettlementKind.Expire)]
    public async Task Late_Settlement_Preserves_A_Newer_Reservation(QuotaProvider provider, string algorithm, QuotaSettlementKind kind) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var first = await fixture.ReserveAsync(QuotaProviderFixture.Request("old", amount: 5, algorithm: algorithm));
        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        var second = await fixture.ReserveAsync(QuotaProviderFixture.Request("new", amount: 5, algorithm: algorithm));

        await SettleAsync(fixture, first.Uid, kind);

        var account = Assert.Single(await fixture.AccountsAsync());
        Assert.Equal(5, account.Reserved);
        Assert.Equal(0, account.Committed);
        Assert.Equal(QuotaReservationState.Pending, (await fixture.ReservationAsync(second.Uid))?.State);
        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.QuotaExceededException>(async () =>
            await fixture.ReserveAsync(QuotaProviderFixture.Request("excess", amount: 6, algorithm: algorithm)));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Out_Of_Order_Sliding_Release_Does_Not_Leave_Released_Usage(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        await fixture.ReserveAsync(QuotaProviderFixture.Request("first", amount: 5, algorithm: QuotaConstants.Algorithms.SlidingWindow));
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = await fixture.ReserveAsync(QuotaProviderFixture.Request("second", amount: 5, algorithm: QuotaConstants.Algorithms.SlidingWindow));
        await SettleAsync(fixture, second.Uid, QuotaSettlementKind.Release);
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));

        var third = await fixture.ReserveAsync(QuotaProviderFixture.Request("third", amount: 10, algorithm: QuotaConstants.Algorithms.SlidingWindow));

        Assert.Equal(QuotaReservationState.Pending, third.State);
        Assert.Equal(10, Assert.Single(await fixture.AccountsAsync()).Reserved);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Ledger_Metric_Filter_Excludes_Other_Items_Before_Paging(QuotaProvider provider) {
        await using var fixture = new QuotaProviderFixture(provider);
        await fixture.InitializeAsync();
        var policy = new QuotaPolicy("requests", 1, QuotaConstants.Algorithms.FixedWindow, 10, TimeSpan.FromMinutes(1), 10);
        var reservation = await fixture.ReserveAsync(new(null, new("subject"), "multi", [
            new(policy, new("calls"), 2), new(policy, new("tokens"), 3),
        ], null));
        await SettleAsync(fixture, reservation.Uid, QuotaSettlementKind.Commit);
        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        foreach (var (metric, amount) in new[] { ("calls", 2L), ("tokens", 3L) }) {
            var entries = await accounting.ListLedgerAsync(new(new("scope"), new("subject"), new QuotaMetric(metric), 1));
            var entry = Assert.Single(entries);
            Assert.Equal(amount, entry.Amount);
            Assert.Equal(reservation.Uid, entry.ReservationUid);
        }
    }

    private static async ValueTask<QuotaReservationView> SettleAsync(
        QuotaProviderFixture fixture,
        Guid uid,
        QuotaSettlementKind kind
    ) {
        using var scope = fixture.CreateScope();
        var accounting = scope.ServiceProvider.GetRequiredService<IQuotaAccounting>();
        return kind switch {
            QuotaSettlementKind.Commit => await accounting.CommitAsync(new(null, new("subject"), uid)),
            QuotaSettlementKind.Release => await accounting.ReleaseAsync(new(null, new("subject"), uid)),
            _ => await accounting.ExpireAsync(uid),
        };
    }

    private static async Task<Exception?> Capture(Func<ValueTask<QuotaReservationView>> operation) {
        try {
            await operation();
            return null;
        } catch (Exception error) {
            return error;
        }
    }
}
