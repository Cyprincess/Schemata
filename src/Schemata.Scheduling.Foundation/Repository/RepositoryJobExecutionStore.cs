using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation;

/// <summary>
///     Default <see cref="IJobExecutionStore{TJob,TExecution}" /> over the Schemata repository
///     persistence (<see cref="IRepository{TEntity}" />). Every transition is a single guarded
///     write: the entity's concurrency stamp serializes competing dispatchers, and a lost race
///     surfaces as <see cref="AbortedException" /> from the store, which the transition reports
///     as <see langword="false" />. Atomicity comes from the backing store whatever engine the
///     application installed for <typeparamref name="TExecution" />; nothing is serialized
///     in-process.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class RepositoryJobExecutionStore<TJob, TExecution>(
    IRepository<TExecution> executions,
    IServiceProvider services,
    TimeProvider? time = null
) : IJobExecutionStore<TJob, TExecution>
    where TJob : SchemataJob
    where TExecution : SchemataJobExecution
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private static readonly QueryOptions Uncached = new(IgnoreCache: true);
    private IUnitOfWork? _unitOfWork;

    #region IJobExecutionStore Members
    public IAsyncEnumerable<TJob> ListActiveJobsAsync(CancellationToken ct) =>
        services.GetRequiredService<IRepository<TJob>>().ListAsync(query => query.Where(job => job.State == JobState.Active), ct);


    /// <inheritdoc />
    public bool TryJoin(IUnitOfWork unitOfWork) {
        try {
            executions.Join(unitOfWork);
            _unitOfWork = unitOfWork;
            return true;
        } catch (InvalidOperationException) {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<MutationResult> CreateAsync(TExecution execution, CancellationToken ct) =>
        services.GetRequiredService<IResourceMutation<TExecution>>().CreateAsync(execution, _unitOfWork, ct);

    /// <inheritdoc />
    public ValueTask<TExecution?> FindAsync(string operation, CancellationToken ct) =>
        executions.FirstOrDefaultAsync(
            query => AsSnapshot(query.Where(row => row.CanonicalName == operation || row.Name == operation)), ct, Uncached);

    /// <inheritdoc />
    public ValueTask<TExecution?> FindAsync(Guid uid, CancellationToken ct) =>
        executions.FirstOrDefaultAsync(query => AsSnapshot(query.Where(row => row.Uid == uid)), ct, Uncached);

    /// <inheritdoc />
    public IAsyncEnumerable<TExecution> ListActiveOccurrencesAsync(string job, Guid? version, CancellationToken ct) =>
        executions.ListAsync(query => query.Where(row => row.Job == job && row.OccurrenceTime != null
            && (row.State == ExecutionState.Pending || row.State == ExecutionState.Running)
            && (version == null || row.ScheduleVersion == version)), ct, Uncached);

    public IAsyncEnumerable<TExecution> ListDueAsync(
        DateTime asOfUtc, int batchSize, (DateTime StartTime, Guid Uid)? after, CancellationToken ct
    ) {
        var claimable = Claimable(asOfUtc);
        return executions.ListAsync(query => {
            var due = query.Where(claimable);
            if (after is { } cursor) {
                var (start, uid) = cursor;
                due = due.Where(row => row.StartTime > start || (row.StartTime == start && row.Uid.CompareTo(uid) > 0));
            }
            return due.OrderBy(row => row.StartTime).ThenBy(row => row.Uid).Take(batchSize);
        }, ct, Uncached);
    }

    public async Task<bool> TryClaimAsync(
        TExecution        execution,
        DateTime          leaseExpireUtc,
        CancellationToken ct
    ) {
        var now = _time.GetUtcNow().UtcDateTime;
        if (!await MatchesAsync(execution, q => q.Where(Claimable(now)).Where(e => e.SettlementState == null), ct)) {
            return false;
        }

        var state = execution.State;
        var expiry = execution.LeaseExpireTime;
        var attempt = execution.Attempt;
        var timestamp = execution.Timestamp;
        var applied = false;
        try {
            execution.State = ExecutionState.Running;
            execution.LeaseExpireTime = leaseExpireUtc;
            execution.Attempt++;
            return applied = await CommitAsync(execution, ct);
        } finally {
            if (!applied) {
                execution.State = state;
                execution.LeaseExpireTime = expiry;
                execution.Attempt = attempt;
                execution.Timestamp = timestamp;
            }
        }
    }

    public Task<bool> IsClaimCurrentAsync(TExecution execution, CancellationToken ct) {
        var now = _time.GetUtcNow().UtcDateTime;
        return MatchesAsync(execution, q => q.Where(e =>
            e.State == ExecutionState.Running && e.LeaseExpireTime > now), ct);
    }

    public async Task<bool> TryRenewLeaseAsync(
        TExecution        execution,
        DateTime          leaseExpireUtc,
        CancellationToken ct
    ) {
        if (!await IsClaimCurrentAsync(execution, ct)) {
            return false;
        }

        return await WriteLeaseAsync(execution, leaseExpireUtc, ct);
    }

    public Task<bool> TryStageSettlementAsync(TExecution execution, CancellationToken ct = default) {
        return CommitAsync(execution, ct);
    }

    public async Task<bool> TryReclaimSettlementAsync(
        TExecution        execution,
        DateTime          leaseExpire,
        CancellationToken ct = default
    ) {
        var now = _time.GetUtcNow().UtcDateTime;
        if (!await MatchesAsync(execution, q => q.Where(e => e.State == ExecutionState.Running
                && e.JobKey != null && e.LeaseExpireTime <= now && e.SettlementState != null), ct)) {
            return false;
        }

        return await WriteLeaseAsync(execution, leaseExpire, ct);
    }

    public Task<bool> TrySettleAsync(TExecution execution, CancellationToken ct, Action? onCommitted = null) =>
        WriteLeaseAsync(execution, null, ct, onCommitted);

    public async Task<bool> TryRequeueAsync(
        TExecution        execution,
        DateTime          nextStartUtc,
        CancellationToken ct
    ) {
        var state = execution.State;
        var start = execution.StartTime;
        var applied = false;
        try {
            execution.State = ExecutionState.Pending;
            execution.StartTime = nextStartUtc;
            return applied = await WriteLeaseAsync(execution, null, ct);
        } finally {
            if (!applied) {
                execution.State = state;
                execution.StartTime = start;
            }
        }
    }

    public async Task FailOrphanedRunningAsync(DateTime failedAtUtc, CancellationToken ct) {
        var orphaned = new List<TExecution>();
        await foreach (var row in executions.ListAsync(
                           q => q.Where(e => e.State == ExecutionState.Running && e.JobKey == null
                               && e.LeaseExpireTime != null && e.LeaseExpireTime <= failedAtUtc), ct, Uncached)) {
            orphaned.Add(row);
        }

        if (orphaned.Count == 0) {
            return;
        }

        foreach (var row in orphaned) {
            var context = new MessageContext(row.MessageContext ?? new());
            var runner = services.GetRequiredService<IMessageExecutionScopeRunner>();
            await runner.RunAsync(context, async (provider, token) => {
                row.State = ExecutionState.Failed;
                row.EndTime = failedAtUtc;
                row.RecentError = "Inline execution ownership expired before completion.";
                await provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>().TrySettleAsync(row, token);
                return true;
            }, ct);
        }

    }

    #endregion

    private IQueryable<TExecution> AsSnapshot(IQueryable<TExecution> query) =>
        _unitOfWork is null && executions is RepositoryBase<TExecution> repository
            ? repository.AsDetachedQuery(query)
            : query;

    private static Expression<Func<TExecution, bool>> Claimable(DateTime now) =>
        row => (row.State == ExecutionState.Pending && row.StartTime <= now)
            || (row.State == ExecutionState.Running && row.JobKey != null && row.LeaseExpireTime <= now);

    private async Task<bool> MatchesAsync(
        TExecution execution,
        Func<IQueryable<TExecution>, IQueryable<TExecution>> eligible,
        CancellationToken ct
    ) {
        var uid = execution.Uid;
        var timestamp = execution.Timestamp;
        try {
            // The provider CAS uses the same stamp that qualified the persisted row here.
            return await executions.AnyAsync(q => eligible(q).Where(e => e.Uid == uid && e.Timestamp == timestamp), ct, Uncached);
        } catch (AbortedException) {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task<bool> WriteLeaseAsync(TExecution execution, DateTime? expiry, CancellationToken ct, Action? onCommitted = null) {
        var previous = execution.LeaseExpireTime;
        var timestamp = execution.Timestamp;
        var applied = false;
        try {
            execution.LeaseExpireTime = expiry;
            if (_unitOfWork is not null || onCommitted is null) {
                return applied = await CommitAsync(execution, ct, onCommitted);
            }

            return applied = await CommitAsync(execution, ct, () => {
                applied = true;
                onCommitted();
            });
        } finally {
            if (!applied) {
                execution.LeaseExpireTime = previous;
                execution.Timestamp = timestamp;
            }
        }
    }

    private async Task<bool> CommitAsync(TExecution execution, CancellationToken ct, Action? onCommitted = null) {
        if (_unitOfWork is { } joined) {
            await StageAsync(execution, joined, ct, onCommitted);
            return true;
        }

        if (onCommitted is not null) {
            var commitEntered = false;
            var rolledBack = false;
            try {
                await using var repository = services.GetRequiredService<IRepository<TExecution>>();
                await using var owned = repository.Begin();
                await StageAsync(execution, owned, ct, onCommitted);
                owned.AddRollbackSink(() => rolledBack = true);
                commitEntered = true;
                await owned.CommitAsync(ct);
                return true;
            } catch (AbortedException) when ((!commitEntered || rolledBack) && !ct.IsCancellationRequested) {
                return false;
            }
        }

        try {
            if (await executions.UpdateAsync(execution, ct) != MutationResult.Applied)
                throw new FailedPreconditionException("Required execution transition was not applied.");
            await executions.CommitAsync(ct);
            return true;
        } catch (AbortedException) {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task StageAsync(TExecution execution, IUnitOfWork unit, CancellationToken ct, Action? onCommitted) {
        if (await services.GetRequiredService<IResourceMutation<TExecution>>()
            .UpdateAsync(execution, unit, ct: ct) != MutationResult.Applied) {
            throw new FailedPreconditionException("Required execution transition was not applied.");
        }

        if (onCommitted is not null) {
            // Committed advisors can wait for the execution that this callback signals.
            unit.AddCommitSink(int.MinValue, _ => {
                onCommitted();
                return Task.CompletedTask;
            });
        }
    }
}
