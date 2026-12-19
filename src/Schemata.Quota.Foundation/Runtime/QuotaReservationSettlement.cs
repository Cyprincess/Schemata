using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Foundation.Runtime;

public sealed class QuotaReservationSettlement(IServiceProvider services, TimeProvider time)
{
    public async Task<QuotaReservationView?> SettleAsync(
        IQuotaStore store,
        Guid reservationUid,
        QuotaSettlementKind kind,
        CancellationToken ct,
        QuotaScope? expectedScope = null,
        QuotaSubject? expectedSubject = null
    ) {
        var reservation = await store.GetReservationAsync(reservationUid, ct);
        if (reservation is null) return null;
        RequireBoundary(reservation, expectedScope, expectedSubject);

        var now = time.GetUtcNow();
        var pending = reservation.State == QuotaReservationState.Pending
                   && (kind != QuotaSettlementKind.Expire || reservation.ExpireTime is not { } expiry || expiry <= now.UtcDateTime);
        var changes = new QuotaAccountChanges(store);
        await changes.LoadAsync(reservation.Items, pending, ct);
        if (pending) {
            var entries = new List<SchemataQuotaLedgerEntry>(reservation.Items.Count);
            Apply(reservation, kind, now, changes, entries);
            await changes.SaveAsync(ct);
            await store.SaveReservationAsync(reservation, ct);
            await store.AddLedgerEntriesAsync(entries, ct);
        }

        return View(reservation, changes);
    }

    internal async Task<int> ExpireBatchAsync(
        IQuotaStore store, IReadOnlyList<SchemataQuotaReservation> batch, DateTimeOffset now, QuotaAccountChanges changes, CancellationToken ct
    ) {
        var pending = batch.Where(reservation => reservation.State == QuotaReservationState.Pending).ToList();
        if (pending.Count == 0) return 0;

        await changes.LoadAsync(pending.SelectMany(reservation => reservation.Items), includeSegments: true, ct);
        var entries = new List<SchemataQuotaLedgerEntry>();
        foreach (var reservation in pending) {
            Apply(reservation, QuotaSettlementKind.Expire, now, changes, entries);
            await store.SaveReservationAsync(reservation, ct);
        }
        await store.AddLedgerEntriesAsync(entries, ct);
        return pending.Count;
    }

    internal async Task<QuotaReservationView> ViewAsync(
        SchemataQuotaReservation reservation, QuotaAccountChanges changes, CancellationToken ct
    ) {
        await changes.LoadAsync(reservation.Items, includeSegments: false, ct);
        return View(reservation, changes);
    }

    internal static void RequireBoundary(SchemataQuotaReservation reservation, QuotaScope? scope, QuotaSubject? subject) {
        if (scope is { } expectedScope && reservation.Scope != expectedScope.Value
         || subject is { } expectedSubject && reservation.Subject != expectedSubject.Value) throw new NotFoundException();
    }

    private void Apply(
        SchemataQuotaReservation reservation, QuotaSettlementKind kind, DateTimeOffset now, QuotaAccountChanges changes,
        List<SchemataQuotaLedgerEntry> entries
    ) {
        foreach (var item in reservation.Items) {
            var change = changes.ForItem(reservation, item);
            var algorithm = services.GetRequiredKeyedService<IQuotaAlgorithm>(item.Algorithm);
            var transition = algorithm.Settle(new(item.ToPolicy(), new(item.Metric), item.Amount, kind, change.Account,
                change.Segments, now, item.WindowStart, item.Uid));
            change.Apply(transition.Committed, transition.Reserved, transition.Available, transition.WindowStart, transition.Segments);
            entries.Add(new() {
                Uid = Guid.NewGuid(), ReservationUid = reservation.Uid, AccountUid = item.AccountUid,
                OperationId = reservation.OperationId, Kind = kind, Amount = item.Amount, CreateTime = now.UtcDateTime,
            });
        }

        reservation.State = kind switch {
            QuotaSettlementKind.Commit => QuotaReservationState.Committed,
            QuotaSettlementKind.Release => QuotaReservationState.Released,
            _ => QuotaReservationState.Expired,
        };
    }

    private static QuotaReservationView View(SchemataQuotaReservation reservation, QuotaAccountChanges changes) {
        var accounts = new List<QuotaAccountView>(reservation.Items.Count);
        foreach (var item in reservation.Items) {
            var account = changes.ForItem(reservation, item).Account;
            accounts.Add(new(item.ToPolicy(), new(item.Metric), account.Committed, account.Reserved, account.Available));
        }

        return new(reservation.Uid, new(reservation.Scope), new(reservation.Subject), reservation.OperationId,
            reservation.State, reservation.ExpireTime is { } expiry ? new DateTimeOffset(expiry, TimeSpan.Zero) : null,
            accounts, null);
    }
}
