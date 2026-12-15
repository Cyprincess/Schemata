using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Quota.Foundation.Jobs;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Quota.Foundation.Runtime;

public sealed class QuotaAccountingService(
    IQuotaStore store,
    QuotaReservationSettlement settlement,
    IServiceProvider services,
    TimeProvider time,
    IQuotaScopeResolver? scopes = null) : IQuotaAccounting
{
    private const int ExpiryBatchSize = 32;

    public async ValueTask<QuotaReservationView> ReserveAsync(
        QuotaReservationRequest request,
        IUnitOfWork? transaction = null,
        CancellationToken ct = default
    ) {
        var scope = await ResolveScopeAsync(request.Scope, ct);
        ValidateSubject(request.Subject);
        if (string.IsNullOrWhiteSpace(request.OperationId)) throw new InvalidArgumentException();
        var charges = Canonicalize(request.Charges);
        var algorithms = new IQuotaAlgorithm[charges.Count];
        for (var i = 0; i < charges.Count; i++) {
            var policy = charges[i].Policy;
            var algorithm = services.GetRequiredKeyedService<IQuotaAlgorithm>(policy.Algorithm);
            algorithm.ValidatePolicy(policy);
            algorithm.ValidateReservation(policy, request.ExpiresAt);
            algorithms[i] = algorithm;
        }
        var fingerprint = QuotaRequestFingerprint.Compute(scope, request.Subject, charges, request.ExpiresAt);

        var outcome = await TransactAsync<(QuotaReservationView? View, QuotaExceededException? Rejection)>(store, transaction, async uow => {
            var now = time.GetUtcNow();
            var changes = new QuotaAccountChanges(store);
            var expired = await store.ListExpiredPendingAsync(scope, request.Subject, now, ExpiryBatchSize, ct,
                preferredOperationId: request.OperationId).ToListAsync(ct);
            var expiryProgress = await settlement.ExpireBatchAsync(expired, now, changes, ct);
            var existing = expired.Find(row => row.OperationId == request.OperationId)
                        ?? await store.FindReservationAsync(scope, request.Subject, request.OperationId, ct);
            if (existing is not null) {
                if (!string.Equals(existing.PayloadFingerprint, fingerprint, StringComparison.Ordinal)) {
                    throw new AlreadyExistsException();
                }

                await changes.SaveAsync(ct);
                return (await settlement.ViewAsync(existing, changes, ct), null);
            }

            var accepted = new (QuotaAccountChanges.AccountChange Change, Guid AllocationUid, QuotaDecision Decision)[charges.Count];
            List<(QuotaCharge Charge, QuotaDecision Decision)>? rejected = null;
            for (var i = 0; i < charges.Count; i++) {
                var charge = charges[i];
                var algorithm = algorithms[i];
                var change = await changes.ForChargeAsync(scope, request.Subject, charge, algorithm, now, ct);
                var allocationUid = Guid.NewGuid();
                var decision = change.Evaluate(algorithm, charge, now, allocationUid);
                if (!decision.Allowed) {
                    (rejected ??= []).Add((charge, decision));
                    continue;
                }

                accepted[i] = (change, allocationUid, decision);
            }

            if (rejected is not null) {
                var failure = CapacityExceeded(scope, request.Subject, rejected);
                if (expiryProgress == 0) throw failure;

                await changes.SaveAsync(ct);
                // Report capacity exhaustion after the expiry-only transaction has committed.
                return (null, failure);
            }

            var items = new List<SchemataQuotaReservationItem>(charges.Count);
            for (var i = 0; i < charges.Count; i++) {
                var charge = charges[i];
                var (change, allocationUid, decision) = accepted[i];
                change.Apply(decision.Committed, decision.Reserved, decision.Available, decision.WindowStart, decision.Segments);
                items.Add(new() {
                    Uid = allocationUid, AccountUid = change.Account.Uid, Metric = charge.Metric.Value,
                    PolicyName = charge.Policy.Name, PolicyVersion = charge.Policy.Version, Amount = charge.Amount,
                    Algorithm = charge.Policy.Algorithm, Limit = charge.Policy.Limit,
                    PeriodTicks = charge.Policy.Period.Ticks, Burst = charge.Policy.Burst, WindowStart = decision.WindowStart,
                });
            }

            await changes.SaveAsync(ct);
            var reservation = new SchemataQuotaReservation {
                Uid = Guid.NewGuid(), Scope = scope.Value, Subject = request.Subject.Value,
                OperationId = request.OperationId, PayloadFingerprint = fingerprint, State = QuotaReservationState.Pending,
                ExpireTime = request.ExpiresAt?.UtcDateTime,
            };
            await store.AddReservationAsync(reservation, items, ct);
            if (request.ExpiresAt is { } expiry && services.GetService<IScheduler>() is { } scheduler) {
                uow.AddCommitSink(CommitOrders.Domain, async token => {
                    await scheduler.TriggerAsync<QuotaExpiryJob>(new() {
                        StartTime = expiry.UtcDateTime,
                        Variables = new Dictionary<string, string?> {
                            [QuotaConstants.Jobs.ReservationUidVariable] = reservation.Uid.ToString("n"),
                        },
                    }, token);
                });
            }

            var views = new QuotaAccountView[charges.Count];
            for (var i = 0; i < charges.Count; i++) {
                var account = accepted[i].Change.Account;
                views[i] = new(charges[i].Policy, charges[i].Metric, account.Committed, account.Reserved, account.Available);
            }
            return (new(reservation.Uid, scope, request.Subject, request.OperationId, reservation.State,
                request.ExpiresAt, views, null), null);
        }, ct);
        if (outcome.Rejection is { } rejection) throw rejection;
        return outcome.View ?? throw new UnreachableException();
    }

    public ValueTask<QuotaReservationView> CommitAsync(
        QuotaSettlementRequest request,
        IUnitOfWork? transaction = null,
        CancellationToken ct = default
    ) {
        return SettleAsync(request, QuotaSettlementKind.Commit, transaction, ct);
    }

    public ValueTask<QuotaReservationView> ReleaseAsync(
        QuotaSettlementRequest request,
        IUnitOfWork? transaction = null,
        CancellationToken ct = default
    ) {
        return SettleAsync(request, QuotaSettlementKind.Release, transaction, ct);
    }

    public async ValueTask<QuotaReservationView> ExpireAsync(
        Guid reservationUid,
        IUnitOfWork? transaction = null,
        CancellationToken ct = default
    ) {
        if (reservationUid == Guid.Empty) throw new InvalidArgumentException();
        return await SettleCoreAsync(reservationUid, QuotaSettlementKind.Expire, transaction, ct);
    }

    public async Task<long> SweepExpiredAsync(CancellationToken ct = default) {
        var now = time.GetUtcNow();
        var settled = 0L;
        int count;
        do {
            ct.ThrowIfCancellationRequested();
            count = await InScopeAsync(async provider => {
                var batchStore = provider.GetRequiredService<IQuotaStore>();
                var batchSettlement = provider.GetRequiredService<QuotaReservationSettlement>();
                return await TransactAsync(batchStore, null, async _ => {
                    var batch = await batchStore.ListExpiredPendingAsync(null, null, now, ExpiryBatchSize, ct).ToListAsync(ct);
                    var changes = new QuotaAccountChanges(batchStore);
                    var progress = await batchSettlement.ExpireBatchAsync(batch, now, changes, ct);
                    await changes.SaveAsync(ct);
                    return progress;
                }, ct);
            });
            settled += count;
        } while (count == ExpiryBatchSize);
        return settled;
    }

    public async ValueTask<IReadOnlyList<SchemataQuotaLedgerEntry>> ListLedgerAsync(
        QuotaLedgerQuery query,
        CancellationToken ct = default
    ) {
        if (string.IsNullOrWhiteSpace(query.Scope.Value) || string.IsNullOrWhiteSpace(query.Subject.Value)
         || query.Metric is { } metric && string.IsNullOrWhiteSpace(metric.Value)
         || query.PageSize is < 1 or > 200 || query.After is { Uid: var uid } && uid == Guid.Empty) {
            throw new InvalidArgumentException();
        }

        return await InScopeAsync(async provider =>
            await provider.GetRequiredService<IQuotaStore>().ListLedgerAsync(query, ct).ToListAsync(ct));
    }

    private async ValueTask<QuotaReservationView> SettleAsync(
        QuotaSettlementRequest request,
        QuotaSettlementKind kind,
        IUnitOfWork? transaction,
        CancellationToken ct
    ) {
        var scope = await ResolveScopeAsync(request.Scope, ct);
        ValidateSubject(request.Subject);
        if (request.ReservationUid == Guid.Empty) throw new InvalidArgumentException();
        return await SettleCoreAsync(request.ReservationUid, kind, transaction, ct, scope, request.Subject);
    }

    private Task<QuotaReservationView> SettleCoreAsync(
        Guid reservationUid,
        QuotaSettlementKind kind,
        IUnitOfWork? transaction,
        CancellationToken ct,
        QuotaScope? expectedScope = null,
        QuotaSubject? expectedSubject = null
    ) {
        return TransactAsync(store, transaction, async _ =>
            await settlement.SettleAsync(reservationUid, kind, ct, expectedScope, expectedSubject) ?? throw new NotFoundException(),
            ct, async () => await InScopeAsync<QuotaReservationView?>(async provider => {
                var currentStore = provider.GetRequiredService<IQuotaStore>();
                var reservation = await currentStore.GetReservationAsync(reservationUid, ct);
                if (reservation is null || reservation.State == QuotaReservationState.Pending) return null;
                QuotaReservationSettlement.RequireBoundary(reservation, expectedScope, expectedSubject);
                return await provider.GetRequiredService<QuotaReservationSettlement>()
                                     .ViewAsync(reservation, new QuotaAccountChanges(currentStore), ct);
            }));
    }

    private async Task<TResult> InScopeAsync<TResult>(Func<IServiceProvider, Task<TResult>> run) {
        var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        return await WithCleanupAsync(() => run(scope.ServiceProvider), scope.DisposeAsync);
    }

    private static async Task<TResult> TransactAsync<TResult>(
        IQuotaStore store, IUnitOfWork? transaction, Func<IUnitOfWork, Task<TResult>> run, CancellationToken ct,
        Func<Task<TResult?>>? readBack = null
    ) {
        if (transaction is not null) {
            store.Join(transaction);
            return await run(transaction);
        }

        var owned = store.Begin(IsolationLevel.Serializable);
        var committed = false;
        TResult result;
        try {
            if (readBack is not null) owned.AddCommitSink(CommitOrders.Domain, _ => {
                committed = true;
                return Task.CompletedTask;
            });
            result = await run(owned);
            await owned.CommitAsync(ct);
        } catch (Exception error) {
            await DisposeAfterFailureAsync(owned.DisposeAsync, error);
            if (error is AbortedException && !committed && readBack is not null) {
                ct.ThrowIfCancellationRequested();
                if (await readBack() is { } settled) return settled;
            }
            throw;
        }

        await owned.DisposeAsync();
        return result;
    }

    private static async Task<TResult> WithCleanupAsync<TResult>(Func<Task<TResult>> run, Func<ValueTask> dispose) {
        TResult result;
        try {
            result = await run();
        } catch (Exception error) {
            await DisposeAfterFailureAsync(dispose, error);
            throw;
        }
        await dispose();
        return result;
    }

    private static async ValueTask DisposeAfterFailureAsync(Func<ValueTask> dispose, Exception error) {
        try { await dispose(); }
        catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
    }

    private async ValueTask<QuotaScope> ResolveScopeAsync(QuotaScope? requested, CancellationToken ct) {
        var scope = requested ?? (scopes is not null ? await scopes.ResolveAsync(ct) : null);
        if (scope is not { } resolved || string.IsNullOrWhiteSpace(resolved.Value)) throw new FailedPreconditionException();
        return resolved;
    }

    private static void ValidateSubject(QuotaSubject subject) {
        if (string.IsNullOrWhiteSpace(subject.Value)) throw new InvalidArgumentException();
    }

    private static IReadOnlyList<QuotaCharge> Canonicalize(IReadOnlyList<QuotaCharge> charges) {
        if (charges is null || charges.Count == 0) throw new InvalidArgumentException();
        var unique = new Dictionary<(string Name, int Version, string Metric), QuotaCharge>();
        foreach (var charge in charges) {
            Validate(charge);
            var key = (charge.Policy.Name, charge.Policy.Version, charge.Metric.Value);
            if (!unique.TryGetValue(key, out var existing)) {
                unique.Add(key, charge);
                continue;
            }

            if (existing.Policy != charge.Policy) throw new InvalidArgumentException();
            unique[key] = existing with { Amount = checked(existing.Amount + charge.Amount) };
        }

        return unique.Values.OrderBy(charge => charge.Policy.Name, StringComparer.Ordinal)
                     .ThenBy(charge => charge.Policy.Version)
                     .ThenBy(charge => charge.Metric.Value, StringComparer.Ordinal).ToList();
    }

    private static void Validate(QuotaCharge charge) {
        if (charge is null || charge.Policy is null
         || string.IsNullOrWhiteSpace(charge.Metric.Value)
         || string.IsNullOrWhiteSpace(charge.Policy.Name)
         || string.IsNullOrWhiteSpace(charge.Policy.Algorithm)
         || charge.Amount <= 0 || charge.Policy.Version <= 0) {
            throw new InvalidArgumentException();
        }
    }

    private static QuotaExceededException CapacityExceeded(
        QuotaScope scope,
        QuotaSubject subject,
        IEnumerable<(QuotaCharge Charge, QuotaDecision Decision)> rejected
    ) {
        var violations = new List<QuotaViolation>();
        TimeSpan? retry = null;
        foreach (var (charge, decision) in rejected) {
            violations.Add(new() {
                Subject = $"{scope.Value}/{subject.Value}", QuotaMetric = charge.Metric.Value,
                QuotaId = $"{charge.Policy.Name}:{charge.Policy.Version}", QuotaValue = charge.Policy.Limit,
                Description = $"Requested {charge.Amount} against {charge.Policy.Limit}.",
            });
            if (decision.RetryAfter is { } delay && (retry is null || delay > retry)) retry = delay;
        }

        var error = new QuotaExceededException(violations);
        if (retry is { } value) (error.Details ??= []).Add(new RetryInfoDetail { RetryDelay = value < TimeSpan.Zero ? TimeSpan.Zero : value });
        return error;
    }
}
