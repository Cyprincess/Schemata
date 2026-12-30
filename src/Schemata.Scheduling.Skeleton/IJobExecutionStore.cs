using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton;

/// <summary>
///     Execution-store provider contract for durable job execution. The Scheduling core consumes
///     this seam; backends implement it, and an application replaces the backend by installing a
///     different provider through dependency injection without touching job registrations or
///     handlers. The <typeparamref name="TExecution" /> entity exists for framework-internal
///     reliable scheduling and audit; it is not a general-purpose business inbox/outbox.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
/// <remarks>
///     <para>
///         The pending set comprises <see cref="ExecutionState.Pending" /> rows whose
///         <see cref="SchemataJobExecution.StartTime" /> has come due, plus
///         <see cref="ExecutionState.Running" /> rows whose lease expired. Lease expiry returns an
///         execution to the pending set, which is the crash-recovery path: a dispatcher that dies
///         mid-run stops renewing, the lease lapses, and any live dispatcher may claim the row
///         again. Inline operations carry renewable ownership leases but have no JobKey; expired
///         inline ownership is failed through <see cref="FailOrphanedRunningAsync" />.
///     </para>
///     <para>
///         Every write is guarded by the row's concurrency token. Implementations provide real
///         atomicity from the backing store; a lost race reports <see langword="false" /> rather
///         than overwriting a row another worker transitioned. In-process locks are not a
///         substitute for cross-process atomicity.
///     </para>
/// </remarks>
public interface IJobExecutionStore<TJob, TExecution>
    where TJob : SchemataJob
    where TExecution : SchemataJobExecution
{
    IAsyncEnumerable<TJob> ListActiveJobsAsync(CancellationToken ct);

    /// <summary>
    ///     Enlists this store in the supplied unit of work. Returns false without enlisting when
    ///     the execution storage cannot share that transaction. After enlistment, reads and writes
    ///     use the supplied unit; its owner alone commits or rolls it back.
    /// </summary>
    bool TryJoin(IUnitOfWork unitOfWork);

    /// <summary>Persists a new execution, using the current transaction if enlisted.</summary>
    Task<MutationResult> CreateAsync(TExecution execution, CancellationToken ct);

    /// <summary>Finds the authoritative operation by resource name or canonical name.</summary>
    ValueTask<TExecution?> FindAsync(string operation, CancellationToken ct);

    /// <summary>Finds an execution by its persistent identifier.</summary>
    ValueTask<TExecution?> FindAsync(Guid uid, CancellationToken ct);

    /// <summary>
    ///     Reads Pending and Running occurrences for the job and optional schedule version,
    ///     regardless of lease expiry or a staged settlement. Explicit runs are excluded.
    /// </summary>
    IAsyncEnumerable<TExecution> ListActiveOccurrencesAsync(string job, Guid? version, CancellationToken ct);

    /// <summary>
    ///     Lists the claimable execution rows: due <see cref="ExecutionState.Pending" /> rows and
    ///     <see cref="ExecutionState.Running" /> rows whose
    ///     <see cref="SchemataJobExecution.LeaseExpireTime" /> is at or before
    ///     <paramref name="asOfUtc" />, ordered by start time and execution UID.
    /// </summary>
    /// <param name="asOfUtc">Instant against which due times and lease expiries are compared.</param>
    /// <param name="batchSize">Maximum number of rows to yield.</param>
    /// <param name="after">Exclusive start-time and UID cursor from the prior page, or null for the first page.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<TExecution> ListDueAsync(
        DateTime asOfUtc, int batchSize, (DateTime StartTime, Guid Uid)? after, CancellationToken ct);

    /// <summary>
    ///     Atomically claims <paramref name="execution" /> for this dispatcher: the row transitions
    ///     to <see cref="ExecutionState.Running" />, <see cref="SchemataJobExecution.Attempt" />
    ///     increments, and <see cref="SchemataJobExecution.LeaseExpireTime" /> is set to
    ///     <paramref name="leaseExpireUtc" />. Reclaiming a lease-expired Running row uses the same
    ///     transition.
    /// </summary>
    /// <param name="execution">The due row read from <see cref="ListDueAsync" />, carrying its expected concurrency token.</param>
    /// <param name="leaseExpireUtc">Instant at which the claim lapses unless renewed or settled.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     <see langword="true" /> when the claim committed; <see langword="false" /> when another
    ///     claimant transitioned the row first.
    /// </returns>
    Task<bool> TryClaimAsync(TExecution execution, DateTime leaseExpireUtc, CancellationToken ct);

    /// <summary>
    ///     Checks the persisted stamp and live Running lease without renewing it. The dispatcher
    ///     calls this after registering local cancellation, before entering the execution pipeline.
    /// </summary>
    Task<bool> IsClaimCurrentAsync(TExecution execution, CancellationToken ct);

    /// <summary>
    ///     Renews the lease of a row this dispatcher claimed, moving
    ///     <see cref="SchemataJobExecution.LeaseExpireTime" /> to <paramref name="leaseExpireUtc" />
    ///     so a long job body outlives the original claim.
    /// </summary>
    /// <param name="execution">The claimed row, carrying its expected concurrency token.</param>
    /// <param name="leaseExpireUtc">The new lease expiry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     <see langword="true" /> when the renewal committed; <see langword="false" /> when the
    ///     row moved on under another worker (for example a <c>:cancel</c>), in which case the
    ///     caller stops the job body and honours the other transition.
    /// </returns>
    Task<bool> TryRenewLeaseAsync(TExecution execution, DateTime leaseExpireUtc, CancellationToken ct);

    /// <summary>Persists the settlement envelope on the claimed Running row without changing its attempt count.</summary>
    Task<bool> TryStageSettlementAsync(TExecution execution, CancellationToken ct = default);

    /// <summary>Renews an expired settlement row for replay without claiming another body attempt.</summary>
    Task<bool> TryReclaimSettlementAsync(TExecution execution, DateTime leaseExpire, CancellationToken ct = default);

    /// <summary>
    ///     Persists the terminal state the caller assigned to <paramref name="execution" />
    ///     (<see cref="ExecutionState.Succeeded" />, <see cref="ExecutionState.Failed" />,
    ///     <see cref="ExecutionState.Blocked" />, <see cref="ExecutionState.Skipped" />, or
    ///     <see cref="ExecutionState.Cancelled" />) and clears <see cref="SchemataJobExecution.LeaseExpireTime" />.
    /// </summary>
    /// <param name="execution">The execution with its terminal fields assigned, carrying its expected concurrency token.</param>
    /// <param name="ct">Cancellation token for the settlement write.</param>
    /// <param name="onCommitted">
    ///     Callback to invoke exactly once after the settlement commit is confirmed and before other
    ///     post-commit callbacks, even if cancellation was requested after the commit. For a joined
    ///     write, the callback runs when the unit owner commits. A lost write, rollback, or unknown
    ///     outcome never invokes it. Forwarding stores pass the callback to the underlying store.
    /// </param>
    /// <returns>
    ///     <see langword="true" /> when the settlement was staged in the joined unit or committed
    ///     independently; <see langword="false" /> when another worker already transitioned the row.
    /// </returns>
    Task<bool> TrySettleAsync(TExecution execution, CancellationToken ct, Action? onCommitted = null);

    /// <summary>
    ///     Returns a failed execution to the pending set for another attempt: the row transitions
    ///     to <see cref="ExecutionState.Pending" /> with <see cref="SchemataJobExecution.StartTime" />
    ///     set to <paramref name="nextStartUtc" /> and the lease cleared, while
    ///     <see cref="SchemataJobExecution.Attempt" /> is retained so the retry ceiling keeps
    ///     counting across attempts.
    /// </summary>
    /// <param name="execution">The claimed row, carrying its expected concurrency token.</param>
    /// <param name="nextStartUtc">Backoff-adjusted instant at which the row becomes due again.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     <see langword="true" /> when the requeue committed; <see langword="false" /> when the
    ///     row moved on under another worker, in which case the caller honours that transition.
    /// </returns>
    Task<bool> TryRequeueAsync(TExecution execution, DateTime nextStartUtc, CancellationToken ct);

    /// <summary>
    ///     Settles inline executions whose renewable ownership lease expired as
    ///     <see cref="ExecutionState.Failed" />. Inline rows have no JobKey and cannot be replayed.
    ///     Rows with a live lease remain owned; lease-less rows have insufficient ownership evidence
    ///     and are left unchanged. Scheduled rows recover through <see cref="ListDueAsync" />.
    ///     Each settlement restores the row's persisted MessageContext in a fresh execution scope
    ///     before storage access and remains guarded by its concurrency token.
    /// </summary>
    /// <param name="failedAtUtc">Instant recorded as <see cref="SchemataJobExecution.EndTime" />.</param>
    /// <param name="ct">Cancellation token.</param>
    Task FailOrphanedRunningAsync(DateTime failedAtUtc, CancellationToken ct);
}
