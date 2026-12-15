using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Foundation.Runtime;

public sealed class RepositoryQuotaStore(
    IRepository<SchemataQuotaAccount> accounts,
    IRepository<SchemataQuotaSegment> segments,
    IRepository<SchemataQuotaReservation> reservations,
    IRepository<SchemataQuotaReservationItem> items,
    IRepository<SchemataQuotaLedgerEntry> ledger) : IQuotaStore
{
    private const int KeyBatchSize = 128;

    public IUnitOfWork Begin(IsolationLevel isolationLevel) {
        var transaction = accounts.Begin(isolationLevel);
        try {
            Join(transaction);
            return transaction;
        } catch (Exception error) {
            try { transaction.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
    }

    public void Join(IUnitOfWork transaction) {
        accounts.Join(transaction);
        segments.Join(transaction);
        reservations.Join(transaction);
        items.Join(transaction);
        ledger.Join(transaction);
    }

    public ValueTask<SchemataQuotaAccount?> FindAccountAsync(
        QuotaScope scope,
        QuotaSubject subject,
        QuotaMetric metric,
        string policyName,
        int policyVersion,
        CancellationToken ct
    ) {
        return accounts.SingleOrDefaultAsync(query => query.Where(account =>
            account.Scope == scope.Value && account.Subject == subject.Value && account.Metric == metric.Value &&
            account.PolicyName == policyName && account.PolicyVersion == policyVersion), ct);
    }

    public async IAsyncEnumerable<SchemataQuotaAccount> ListAccountsAsync(
        IReadOnlyCollection<Guid> accountUids,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        foreach (var keys in accountUids.Chunk(KeyBatchSize)) {
            await foreach (var account in accounts.ListAsync(query => query.Where(row => keys.Contains(row.Uid)), ct)) {
                yield return account;
            }
        }
    }

    public async IAsyncEnumerable<SchemataQuotaSegment> ListSegmentsAsync(
        IReadOnlyCollection<Guid> accountUids,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        foreach (var keys in accountUids.Chunk(KeyBatchSize)) {
            await foreach (var segment in segments.ListAsync(query => query.Where(row => keys.Contains(row.AccountUid)), ct)) {
                yield return segment;
            }
        }
    }

    public async ValueTask<SchemataQuotaReservation?> FindReservationAsync(
        QuotaScope scope,
        QuotaSubject subject,
        string operationId,
        CancellationToken ct
    ) {
        var reservation = await reservations.SingleOrDefaultAsync(query => query.Where(row =>
            row.Scope == scope.Value && row.Subject == subject.Value && row.OperationId == operationId), ct);
        return await PopulateItemsAsync(reservation, ct);
    }

    public async ValueTask<SchemataQuotaReservation?> GetReservationAsync(Guid reservationUid, CancellationToken ct) {
        var reservation = await reservations.SingleOrDefaultAsync(query => query.Where(row => row.Uid == reservationUid), ct);
        return await PopulateItemsAsync(reservation, ct);
    }

    public async IAsyncEnumerable<SchemataQuotaReservation> ListExpiredPendingAsync(
        QuotaScope? scope,
        QuotaSubject? subject,
        DateTimeOffset now,
        int maxBatchSize,
        [EnumeratorCancellation] CancellationToken ct,
        string? preferredOperationId = null
    ) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        var threshold = now.UtcDateTime;
        var batch = await reservations.ListAsync(query => {
            query = query.Where(row => row.State == QuotaReservationState.Pending && row.ExpireTime <= threshold);
            if (scope is { } s) query = query.Where(row => row.Scope == s.Value);
            if (subject is { } owner) query = query.Where(row => row.Subject == owner.Value);
            var ordered = preferredOperationId is null
                ? query.OrderBy(row => row.ExpireTime)
                : query.OrderByDescending(row => row.OperationId == preferredOperationId).ThenBy(row => row.ExpireTime);
            return ordered.ThenBy(row => row.Uid).Take(maxBatchSize);
        }, ct).ToListAsync(ct);
        if (batch.Count == 0) yield break;

        var byReservation = batch.ToDictionary(row => row.Uid);
        foreach (var reservation in batch) reservation.Items = [];
        foreach (var keys in byReservation.Keys.Chunk(KeyBatchSize)) {
            await foreach (var item in items.ListAsync(query => query.Where(row => keys.Contains(row.ReservationUid))
                .OrderBy(row => row.PolicyName).ThenBy(row => row.Metric).ThenBy(row => row.PolicyVersion), ct)) {
                byReservation[item.ReservationUid].Items.Add(item);
            }
        }
        foreach (var reservation in batch) yield return reservation;
    }

    public async IAsyncEnumerable<SchemataQuotaLedgerEntry> ListLedgerAsync(
        QuotaLedgerQuery query,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        await using var read = ledger.Begin();
        reservations.Join(read);
        var owners = (await QueryRootAsync(reservations, ct)).Where(row =>
            row.Scope == query.Scope.Value && row.Subject == query.Subject.Value);
        IQueryable<SchemataQuotaReservationItem>? metricItems = null;
        IQueryable<SchemataQuotaAccount>? metricAccounts = null;
        if (query.Metric is { } metric) {
            items.Join(read);
            accounts.Join(read);
            metricItems = (await QueryRootAsync(items, ct)).Where(row => row.Metric == metric.Value);
            metricAccounts = (await QueryRootAsync(accounts, ct)).Where(row =>
                row.Scope == query.Scope.Value && row.Subject == query.Subject.Value && row.Metric == metric.Value);
        }

        await foreach (var entry in ledger.ListAsync(source => {
            source = source.Where(row => owners.Any(owner => owner.Uid == row.ReservationUid));
            if (metricItems is not null && metricAccounts is not null) {
                source = source.Where(row => metricItems.Any(item => item.ReservationUid == row.ReservationUid
                    && item.AccountUid == row.AccountUid) && metricAccounts.Any(account => account.Uid == row.AccountUid));
            }

            if (query.After is { } after) {
                var uid = after.Uid;
                source = after.CreateTime is { } created
                    ? source.Where(row => row.CreateTime == null || row.CreateTime < created ||
                        row.CreateTime == created && row.Uid.CompareTo(uid) > 0)
                    : source.Where(row => row.CreateTime == null && row.Uid.CompareTo(uid) > 0);
            }

            return source.OrderByDescending(row => row.CreateTime.HasValue)
                         .ThenByDescending(row => row.CreateTime).ThenBy(row => row.Uid).Take(query.PageSize);
        }, ct)) yield return entry;
    }

    public async Task AddAccountAsync(SchemataQuotaAccount account, CancellationToken ct) {
        if (account.Uid == Guid.Empty) account.Uid = Guid.NewGuid();
        RequireApplied(await accounts.AddAsync(account, ct));
    }

    public async Task SaveAccountAsync(SchemataQuotaAccount account, CancellationToken ct) {
        RequireCas(account.Timestamp);
        RequireApplied(await accounts.UpdateAsync(account, ct));
    }

    public async Task ReplaceSegmentsAsync(
        Guid accountUid,
        IReadOnlyList<SchemataQuotaSegment> current,
        IReadOnlyList<SchemataQuotaSegment> replacement,
        CancellationToken ct
    ) {
        if (ReferenceEquals(current, replacement)) return;
        var byUid = current.ToDictionary(segment => segment.Uid);
        foreach (var segment in replacement) {
            if (!byUid.Remove(segment.Uid, out var existing)) {
                if (segment.Uid == Guid.Empty) segment.Uid = Guid.NewGuid();
                segment.AccountUid = accountUid;
                RequireApplied(await segments.AddAsync(segment, ct));
                continue;
            }

            if (existing.StartTime == segment.StartTime && existing.ExpireTime == segment.ExpireTime
             && existing.Committed == segment.Committed && existing.Reserved == segment.Reserved) continue;

            existing.StartTime = segment.StartTime;
            existing.ExpireTime = segment.ExpireTime;
            existing.Committed = segment.Committed;
            existing.Reserved = segment.Reserved;
            RequireApplied(await segments.UpdateAsync(existing, ct));
        }

        foreach (var removed in byUid.Values) RequireApplied(await segments.RemoveAsync(removed, ct));
    }

    public async Task AddReservationAsync(
        SchemataQuotaReservation reservation,
        IReadOnlyList<SchemataQuotaReservationItem> reservationItems,
        CancellationToken ct
    ) {
        if (reservation.Uid == Guid.Empty) reservation.Uid = Guid.NewGuid();
        RequireApplied(await reservations.AddAsync(reservation, ct));
        foreach (var item in reservationItems) {
            if (item.Uid == Guid.Empty) item.Uid = Guid.NewGuid();
            item.ReservationUid = reservation.Uid;
        }

        if (reservationItems.Count > 0) await items.AddRangeAsync(reservationItems, ct);
        reservation.Items = reservationItems.ToList();
    }

    public async Task SaveReservationAsync(SchemataQuotaReservation reservation, CancellationToken ct) {
        RequireCas(reservation.Timestamp);
        RequireApplied(await reservations.UpdateAsync(reservation, ct));
    }

    public async Task AddLedgerEntriesAsync(IReadOnlyList<SchemataQuotaLedgerEntry> entries, CancellationToken ct) {
        foreach (var entry in entries) if (entry.Uid == Guid.Empty) entry.Uid = Guid.NewGuid();
        if (entries.Count > 0) await ledger.AddRangeAsync(entries, ct);
    }

    private async ValueTask<SchemataQuotaReservation?> PopulateItemsAsync(
        SchemataQuotaReservation? reservation,
        CancellationToken ct
    ) {
        if (reservation is null) return null;
        reservation.Items = await items.ListAsync(query => query.Where(row => row.ReservationUid == reservation.Uid)
                                                                 .OrderBy(row => row.PolicyName).ThenBy(row => row.Metric), ct)
            .ToListAsync(ct);
        return reservation;
    }

    private static Task<IQueryable<TEntity>> QueryRootAsync<TEntity>(IRepository<TEntity> repository, CancellationToken ct)
        where TEntity : class {
        return repository is IRepositoryQueryRoot<TEntity> source ? source.GetQueryRootAsync(ct)
            : throw new FailedPreconditionException(innerException: new InvalidOperationException(
                "Quota ledger queries require composable repository query roots."));
    }

    private static void RequireCas(Guid timestamp) {
        if (timestamp == Guid.Empty) {
            throw new FailedPreconditionException(innerException: new InvalidOperationException(
                "Quota updates require a repository-loaded concurrency timestamp and provider CAS support."));
        }
    }

    private static void RequireApplied(MutationResult result) {
        if (result != MutationResult.Applied) {
            throw new FailedPreconditionException(innerException: new InvalidOperationException(
                "A repository advisor prevented a mandatory quota write."));
        }
    }
}
