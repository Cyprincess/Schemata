using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Foundation.Runtime;

internal sealed class QuotaAccountChanges(IQuotaStore store)
{
    private readonly Dictionary<Guid, AccountChange> _byUid = [];
    private readonly Dictionary<(string Scope, string Subject, string Metric, string Policy, int Version), AccountChange> _byKey = [];

    internal async Task LoadAsync(IEnumerable<SchemataQuotaReservationItem> items, bool includeSegments, CancellationToken ct) {
        var missing = new HashSet<Guid>();
        foreach (var item in items) {
            if (!_byUid.ContainsKey(item.AccountUid)) missing.Add(item.AccountUid);
        }
        if (missing.Count == 0) return;

        await foreach (var account in store.ListAccountsAsync(missing, ct)) Track(account);
        if (!includeSegments) return;

        var segments = await store.ListSegmentsAsync(missing, ct).ToListAsync(ct);
        foreach (var group in segments.GroupBy(segment => segment.AccountUid)) {
            if (_byUid.TryGetValue(group.Key, out var change)) change.LoadSegments(group.OrderBy(row => row.StartTime).ToList());
        }
    }

    internal async Task<AccountChange> ForChargeAsync(
        QuotaScope scope, QuotaSubject subject, QuotaCharge charge, IQuotaAlgorithm algorithm,
        DateTimeOffset now, CancellationToken ct
    ) {
        var policy = charge.Policy;
        var fingerprint = QuotaRequestFingerprint.ComputePolicy(policy);
        if (_byKey.TryGetValue((scope.Value, subject.Value, charge.Metric.Value, policy.Name, policy.Version), out var loaded)) {
            RequirePolicy(loaded.Account, fingerprint);
            return loaded;
        }

        var account = await store.FindAccountAsync(scope, subject, charge.Metric, policy.Name, policy.Version, ct);
        if (account is null) {
            return Track(new() {
                Uid = Guid.NewGuid(), Scope = scope.Value, Subject = subject.Value, Metric = charge.Metric.Value,
                PolicyName = policy.Name, PolicyVersion = policy.Version, PolicyFingerprint = fingerprint,
                Available = algorithm.ComputeInitialAvailable(policy), WindowStart = now,
            }, isNew: true);
        }

        RequirePolicy(account, fingerprint);
        var change = Track(account);
        var segments = await store.ListSegmentsAsync([account.Uid], ct).ToListAsync(ct);
        segments.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));
        change.LoadSegments(segments);
        return change;
    }

    private static void RequirePolicy(SchemataQuotaAccount account, string fingerprint) {
        if (!string.Equals(account.PolicyFingerprint, fingerprint, StringComparison.Ordinal)) {
            throw new FailedPreconditionException();
        }
    }

    internal AccountChange ForItem(SchemataQuotaReservation reservation, SchemataQuotaReservationItem item) {
        if (!_byUid.TryGetValue(item.AccountUid, out var change)) throw new FailedPreconditionException();
        var account = change.Account;
        if (account.Scope != reservation.Scope || account.Subject != reservation.Subject || account.Metric != item.Metric
         || account.PolicyName != item.PolicyName || account.PolicyVersion != item.PolicyVersion) {
            throw new FailedPreconditionException();
        }
        return change;
    }

    internal async Task SaveAsync(CancellationToken ct) {
        foreach (var change in _byUid.Values) {
            if (!change.Changed) continue;
            if (change.IsNew) await store.AddAccountAsync(change.Account, ct);
            else await store.SaveAccountAsync(change.Account, ct);
            await store.ReplaceSegmentsAsync(change.Account.Uid, change.OriginalSegments, change.Segments, ct);
        }
    }

    private AccountChange Track(SchemataQuotaAccount account, bool isNew = false) {
        var change = new AccountChange(account, isNew);
        _byUid.Add(account.Uid, change);
        _byKey.Add((account.Scope, account.Subject, account.Metric, account.PolicyName, account.PolicyVersion), change);
        return change;
    }

    internal sealed class AccountChange(SchemataQuotaAccount account, bool isNew)
    {
        internal SchemataQuotaAccount Account { get; } = account;
        internal bool IsNew { get; } = isNew;
        internal bool Changed { get; private set; }
        internal IReadOnlyList<SchemataQuotaSegment> OriginalSegments { get; private set; } = [];
        internal IReadOnlyList<SchemataQuotaSegment> Segments { get; private set; } = [];

        internal void LoadSegments(IReadOnlyList<SchemataQuotaSegment> segments) {
            OriginalSegments = segments;
            Segments = CopySegments(segments);
        }

        internal QuotaDecision Evaluate(IQuotaAlgorithm algorithm, QuotaCharge charge, DateTimeOffset now, Guid allocationUid) {
            var account = IsNew ? Account : new SchemataQuotaAccount {
                Uid = Account.Uid, Scope = Account.Scope, Subject = Account.Subject, Metric = Account.Metric,
                PolicyName = Account.PolicyName, PolicyVersion = Account.PolicyVersion,
                PolicyFingerprint = Account.PolicyFingerprint, Timestamp = Account.Timestamp,
                CreateTime = Account.CreateTime, UpdateTime = Account.UpdateTime, Committed = Account.Committed,
                Reserved = Account.Reserved, Available = Account.Available, WindowStart = Account.WindowStart,
            };
            var segments = Changed ? CopySegments(Segments) : Segments;
            return algorithm.Evaluate(new(charge.Policy, charge.Metric, charge.Amount, account, segments, now, allocationUid));
        }

        internal void Apply(long committed, long reserved, decimal available, DateTimeOffset windowStart,
            IReadOnlyList<SchemataQuotaSegment> segments) {
            Account.Committed = committed;
            Account.Reserved = reserved;
            Account.Available = available;
            Account.WindowStart = windowStart;
            Segments = segments;
            Changed = true;
        }

        private static IReadOnlyList<SchemataQuotaSegment> CopySegments(IReadOnlyList<SchemataQuotaSegment> segments) {
            if (segments.Count == 0) return [];
            var copy = new SchemataQuotaSegment[segments.Count];
            for (var i = 0; i < copy.Length; i++) {
                var segment = segments[i];
                copy[i] = new() {
                    Uid = segment.Uid, AccountUid = segment.AccountUid, StartTime = segment.StartTime,
                    ExpireTime = segment.ExpireTime, Committed = segment.Committed, Reserved = segment.Reserved,
                };
            }
            return copy;
        }
    }
}
