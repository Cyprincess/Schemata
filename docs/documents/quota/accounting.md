# Accounting lifecycle

`IQuotaAccounting` coordinates weighted reservations, settlement, and reads over a persisted ledger. A reservation is an accounting record, not a record of whether the caller's work succeeded.

## Where the code lives

- `src/Schemata.Quota.Foundation/Runtime/QuotaAccountingService.cs`: request normalization, capacity checks, expiry batches, and transaction boundaries.
- `src/Schemata.Quota.Foundation/Runtime/QuotaReservationSettlement.cs` and `QuotaAccountChanges.cs`: settlement and account transitions.
- `src/Schemata.Quota.Foundation/Runtime/RepositoryQuotaStore.cs` and `QuotaRequestFingerprint.cs`: repository persistence, paging, and replay identity.
- `src/Schemata.Quota.Foundation/Jobs/QuotaExpiryJob.cs`: targeted expiry and explicit sweeps.

## Weighted reservation

Submit a nonblank operation ID and at least one `QuotaCharge`. Each charge names a metric and includes a policy and positive amount. The runtime groups charges by `(Policy.Name, Policy.Version, Metric.Value)`, rejects conflicting policy values for the same group, sums amounts with checked arithmetic, and sorts the groups before evaluation. It resolves each keyed algorithm and validates the policy before starting the transaction.

Reserve evaluates all charges before applying any. If any group exceeds capacity, it applies none of the new reservation's charges. It reports all rejected groups and, where available, the longest reported retry delay. If lazy expiry made progress, an owned transaction commits those recovery changes before returning the capacity error. With a caller-owned unit of work, the expiry-only changes are staged there; the caller still owns commit or rollback.

## Idempotency

The reservation key is `(Scope, Subject, OperationId)`. The fingerprint covers scope, subject, normalized charges including policy values, and optional expiration as a UTC instant, without changing the supplied scope or subject strings. Reordering equivalent charges or splitting the same aggregate amount does not change their identity.

A matching replay returns the stored reservation's current state and current persisted account views, without charging again. A mismatched fingerprint for the same key reports `AlreadyExists`. A concurrency error from an overlapping first insert can still reach the caller; the reserve path does not automatically retry a lost race.

## Policy identity

`SchemataQuotaAccount.PolicyFingerprint` records the policy definition used to initialize
the account. Reusing the same account key with a different policy fingerprint fails with
`FAILED_PRECONDITION`, including for a new operation ID. Choose a new policy version for a
different definition. [Remote policy admission](transports.md#activation-and-trust-boundary)
is a separate opt-in pipeline advisor on `ReserveQuotaControlRequest` that runs before accounting.

## Transactions and concurrency

Standalone reserve and settlement own a serializable unit of work. Enlisted calls join the supplied unit of work without changing its isolation level. The repository store joins all five repositories, uses the loaded account and reservation concurrency stamps, and requires an applied result for writes that return a mutation outcome. Item and ledger inserts use `AddRangeAsync`, which does not expose per-row outcomes. Avoid advisors that suppress writes to these records.

An independently owned settlement that fails with `Aborted` before confirmed commit can, after successful cleanup, read a terminal reservation in a fresh scope. That readback returns the winning state without another ledger batch. An enlisted abort is returned to the caller, and a cleanup failure prevents readback. If both an operation and its cleanup throw, the aggregate preserves the operation exception first. A post-commit error is not evidence of rollback.

## Settlement and ledger

`CommitAsync` and `ReleaseAsync` verify the requested scope and subject against the reservation. `ExpireAsync` is an internal accounting operation identified by reservation UID; it has no caller-scope parameter. The first terminal transition wins. Subsequent settlements of that row return its existing state, even if the caller asks for a different terminal state.

Settlement evaluates each item with its stored policy snapshot, originating window and allocation UID. Fixed-window changes stay within the original live window; sliding-window changes stay within the item's live segment. The terminal transition saves its reservation and account changes together with one ledger entry per item. A ledger amount records the original reserved amount, even when an expired window or segment means no further capacity changes.

The ledger is append-only through this API. Its rows include a UID, reservation and account UIDs, operation ID, settlement kind, amount, and creation time. The read first restricts results to the requested scope and subject, then applies an optional metric filter and a cursor. Sorting is by creation time descending (null last) and UID ascending.

## Expiry

Reserve checks up to 32 due pending rows for the same scope and subject, prioritizing an expired reservation with the same operation ID. `SweepExpiredAsync` uses independent transactions to process due reservations across scopes in batches, without a remote endpoint. These recovery paths work without Scheduling.

With Scheduling active, a newly accepted reservation with an expiration registers a `CommitOrders.Domain`
post-commit sink that resolves `IScheduler` inside the callback and submits `QuotaExpiryJob` through the
execution-side trigger using the current scope's `AdviceContext`, without selecting a public
transport again. Rollbacks, replays, and missing-expiry
reservations do not resolve the scheduler or create triggers. When no scheduler is installed, the commit
sink returns cleanly. The job targets the reservation by UID; a separately configured job can opt into a
sweep using `sweep=true` instead of `reservation_uid`. Configure a durable Scheduling execution store for
restart recovery. If scheduling fails after commit, the reservation remains committed without charging again
or triggering a compensating sweep; use lazy expiry or an explicit sweep to recover it.

## Caveats

Expiration is settled, not a synchronous precondition on commit or release: either can settle a pending row after its due time if no expiry path has claimed it yet. An explicit expiry call returns a pending row unchanged when the stored expiration is in the future; it can expire a reservation with no stored deadline. Keep this API and sweeps inside a trusted application boundary.

## See also

- [Quota overview](overview.md)
- [Quota algorithms](algorithms.md)
- [Quota transports](transports.md)
- [Unit of work](../repository/unit-of-work.md)
