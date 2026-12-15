using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Settlement;

internal sealed class JobSettlement<TJob, TExecution> : IJobSettlement<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    #region IJobSettlement Members

    public async Task<SettlementOutcome> SettleAsync(
        JobExecutionLease<TJob, TExecution> lease,
        JobExecutionResult<TJob>?           result,
        CancellationToken                   ct = default
    ) {
        var state = await lease.TransitionAsync(
            (services, store, token) => SettleCoreAsync(lease, services, store, lease.Execution, result, token), ct);

        return state.Outcome;
    }

    #endregion

    internal static JobExecutionResult<TJob> RestoreResult(TExecution execution) {
        if (execution.SettlementState is not { } state
            || execution.SettlementEndTime is not { } end
            || execution.SettlementJobState is not { } jobState
            || execution.SettlementRecentRunTime is not { } recentRun) {
            throw new InvalidOperationException("The execution settlement envelope is incomplete.");
        }

        return new(new TJob {
            CanonicalName = execution.Job,
            JobKey = execution.JobKey,
            ArgsJson = execution.ArgsJson,
            ScheduleVersion = execution.ScheduleVersion,
            ScheduleType = ScheduleType.OneTime,
            State = jobState,
            RecentRunTime = recentRun,
            RecentError = execution.SettlementRecentError,
            NextRunTime = execution.SettlementNextRunTime,
        }, state, end, execution.SettlementError);
    }

    private static void CopyResult(TJob source, TJob target) {
        target.State = source.State;
        target.RecentRunTime = source.RecentRunTime;
        target.RecentError = source.RecentError;
        target.NextRunTime = source.NextRunTime;
    }

    private static async Task<SettlementState> SettleCoreAsync(
        JobExecutionLease<TJob, TExecution>  lease,
        IServiceProvider                     services,
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        JobExecutionResult<TJob>?            result,
        CancellationToken                    ct
    ) {
        if (execution.SettlementState is not null) {
            result = RestoreResult(execution);
        }

        if (result is null) {
            throw new InvalidOperationException("A terminal execution result is required for initial settlement.");
        }

        var support = services.GetRequiredService<SchedulingHandlerSupport<TJob, TExecution>>();
        var jobs = services.GetService<IRepository<TJob>>();
        if (jobs is null) {
            if (execution.SettlementState is null) {
                Project(result.Job, result, support.Scheduler.Time.GetUtcNow().UtcDateTime, support, 0);
                AssignEnvelope(execution, result);
            }

            var settled = await SettleExecutionAsync(store, execution, result, ct);
            return new(new SettlementOutcome(settled, true, null), null, 0);
        }

        var executions = services.GetService<IRepository<TExecution>>();
        SettlementState state;
        if (executions is not null && await TryBeginSharedAsync(jobs, executions) is { } unit) {
            await using (unit) {
                state = await SettleAtomicAsync(lease, services, jobs, executions, unit, execution, result, support, ct);
            }
        } else {
            // A rejected join completes the job repository; the schedule stage needs a fresh scope.
            state = await lease.RecoverAsync(
                (fresh, _, token) => SettleSequentialAsync(lease, fresh, store, execution, result, token), ct);
        }

        if (state.Rearmed is { } rearmed) {
            await support.RefreshTimerAsync(rearmed, state.Replayed);
            await support.NotifyScheduledAsync(rearmed, ct);
        }

        return state;
    }

    private static async Task<IUnitOfWork?> TryBeginSharedAsync(
        IRepository<TJob>       jobs,
        IRepository<TExecution> executions
    ) {
        IUnitOfWork? unit = null;
        try {
            unit = jobs.Begin();
            executions.Join(unit);
            return unit;
        } catch (InvalidOperationException) {
            if (unit is not null) {
                await unit.DisposeAsync();
            }

            return null;
        }
    }

    private static async Task<SettlementState> SettleAtomicAsync(
        JobExecutionLease<TJob, TExecution>  lease,
        IServiceProvider                     services,
        IRepository<TJob>                    jobs,
        IRepository<TExecution>              executions,
        IUnitOfWork                          unit,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        SchedulingHandlerSupport<TJob, TExecution> support,
        CancellationToken                    ct
    ) {
        var now = support.Scheduler.Time.GetUtcNow().UtcDateTime;
        var mutation = services.GetRequiredService<IResourceMutation<TJob>>();
        var replayed = 0;
        var commitEntered = false;
        var rolledBack = false;
        var original = ReadOriginalProgress(execution);
        var expiry = execution.LeaseExpireTime;
        var timestamp = execution.Timestamp;
        Exception? failure = null;

        try {
            var persisted = await FindJobAsync(jobs, execution, result.Job, ct);
            var recovered = execution.SettlementState is not null;
            var owned = OwnsProjection(execution, persisted, result.Job, recovered);
            replayed = recovered ? -1 : owned && persisted is not null ? Replayed(support, persisted) : 0;
            if (!recovered) {
                original = owned && persisted is not null ? ProgressOf(persisted) : null;
                AssignOriginalProgress(execution, original);
                Project(result.Job, result, now, support, replayed);
                AssignEnvelope(execution, result);
            }

            if (owned && persisted is not null) {
                CopyResult(result.Job, persisted);

                if (await mutation.UpdateAsync(persisted, unit, ct: ct) != MutationResult.Applied) {
                    failure = new FailedPreconditionException("Job settlement was not applied.");
                    await unit.RollbackAsync(ct);
                    return await RecoverEnvelopeAsync(lease, execution, result, failure, ct);
                }

                if (persisted.State == JobState.Active && persisted.NextRunTime is not null) {
                    try {
                        await support.ReplacePendingExecutionAsync(persisted, executions, services, unit, ct);
                    } catch (Exception error) when (error is not OperationCanceledException) {
                        failure = error;
                        await unit.RollbackAsync(ct);
                        return await RecoverEnvelopeAsync(lease, execution, result, failure, ct);
                    }
                }
            }

            if (!await StageExecutionAsync(services, execution, result, unit, ct)) {
                await unit.RollbackAsync(ct);
                return new(new SettlementOutcome(false, false,
                    new FailedPreconditionException("Execution settlement was not applied.")), null, 0);
            }

            unit.AddRollbackSink(() => rolledBack = true);
            commitEntered = true;
            await unit.CommitAsync(ct);

            var rearmed = owned && persisted is not null
                && persisted.State == JobState.Active && persisted.NextRunTime is not null
                ? persisted
                : null;
            return new(new SettlementOutcome(true, true, null), rearmed, replayed);
        } catch (Exception error) when (error is not OperationCanceledException) {
            if (commitEntered && !rolledBack) throw;
            failure ??= error;
            if (!commitEntered) {
                try {
                    await unit.RollbackAsync(ct);
                } catch (Exception rollback) {
                    throw new AggregateException(failure, rollback);
                }
            }

            // A rolled-back job update must not cause another body attempt. Persist the envelope
            // using the original execution stamp; a competing claim or durable settle defeats it.
            execution.LeaseExpireTime = expiry;
            execution.Timestamp = timestamp;
            AssignOriginalProgress(execution, original);
            return await RecoverEnvelopeAsync(lease, execution, result, failure, ct);
        }
    }

    private static async Task<SettlementState> SettleSequentialAsync(
        JobExecutionLease<TJob, TExecution>  lease,
        IServiceProvider                     services,
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        CancellationToken                    ct
    ) {
        var support = services.GetRequiredService<SchedulingHandlerSupport<TJob, TExecution>>();
        var jobs = services.GetRequiredService<IRepository<TJob>>();
        var executions = services.GetService<IRepository<TExecution>>();
        var now = support.Scheduler.Time.GetUtcNow().UtcDateTime;
        TJob? rearmed = null;
        var mutation = services.GetRequiredService<IResourceMutation<TJob>>();
        var persisted = await FindJobAsync(jobs, execution, result.Job, ct);
        var recovered = execution.SettlementState is not null;
        var owned = OwnsProjection(execution, persisted, result.Job, recovered);
        var replayed = recovered ? -1 : owned && persisted is not null ? Replayed(support, persisted) : 0;
        if (!recovered) {
            AssignOriginalProgress(execution, owned && persisted is not null ? ProgressOf(persisted) : null);
            Project(result.Job, result, now, support, replayed);
        }

        AssignEnvelope(execution, result);
        if (!await store.TryStageSettlementAsync(execution, ct)) {
            return new(new SettlementOutcome(false, false, new AbortedException()), null, 0);
        }

        if (owned && persisted is not null) {
            CopyResult(result.Job, persisted);
            await using (var unit = jobs.Begin()) {
                if (await mutation.UpdateAsync(persisted, unit, ct: ct) != MutationResult.Applied) {
                    await unit.RollbackAsync(ct);
                    return new(new SettlementOutcome(false, false,
                        new FailedPreconditionException("Job settlement was not applied.")), null, 0);
                }
                await unit.CommitAsync(ct);
            }

            if (persisted.State == JobState.Active && persisted.NextRunTime is not null) {
                if (executions is not null && await StagePendingAsync(services, executions, persisted, support, ct) is { } failure) {
                    return new(new SettlementOutcome(false, false, failure), null, 0);
                }
                rearmed = persisted;
            }
        }

        var settled = await lease.RecoverAsync(
            (_, current, token) => SettleExecutionAsync(current, execution, result, token), ct);
        return new(new SettlementOutcome(settled, true, null), rearmed, replayed);
    }

    private static async Task<Exception?> StagePendingAsync(
        IServiceProvider                     services,
        IRepository<TExecution>              executions,
        TJob                                 job,
        SchedulingHandlerSupport<TJob, TExecution> support,
        CancellationToken                    ct
    ) {
        await using var unit = executions.Begin();
        try {
            await support.ReplacePendingExecutionAsync(job, executions, services, unit, ct);
        } catch (Exception error) when (error is not OperationCanceledException) {
            return error;
        }
        await unit.CommitAsync(ct);
        return null;
    }

    private static async Task<SettlementState> RecoverEnvelopeAsync(
        JobExecutionLease<TJob, TExecution> lease,
        TExecution                          execution,
        JobExecutionResult<TJob>            result,
        Exception                           failure,
        CancellationToken                   ct
    ) {
        try {
            execution.State = ExecutionState.Running;
            execution.EndTime = null;
            AssignEnvelope(execution, result);
            var staged = await lease.RecoverAsync(
                (_, store, token) => store.TryStageSettlementAsync(execution, token), ct);
            var outcome = staged
                ? failure
                : new AggregateException(failure, new AbortedException());
            return new(new SettlementOutcome(false, false, outcome), null, 0);
        } catch (Exception error) when (error is not OperationCanceledException) {
            return new(new SettlementOutcome(false, false, new AggregateException(failure, error)), null, 0);
        }
    }

    private static async Task<bool> StageExecutionAsync(
        IServiceProvider       services,
        TExecution             execution,
        JobExecutionResult<TJob> result,
        IUnitOfWork            unit,
        CancellationToken      ct
    ) {
        AssignResult(execution, result);
        return await services.GetRequiredService<IResourceMutation<TExecution>>()
            .UpdateAsync(execution, unit, ct: ct) == MutationResult.Applied;
    }

    private static Task<bool> SettleExecutionAsync(
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        CancellationToken                    ct
    ) {
        AssignResult(execution, result);
        return store.TrySettleAsync(execution, ct);
    }

    private static void AssignEnvelope(TExecution execution, JobExecutionResult<TJob> result) {
        execution.SettlementState = result.State;
        execution.SettlementEndTime = result.EndTime;
        execution.SettlementError = result.Error;
        execution.SettlementJobState = result.Job.State;
        execution.SettlementRecentRunTime = result.Job.RecentRunTime;
        execution.SettlementRecentError = result.Job.RecentError;
        execution.SettlementNextRunTime = result.Job.NextRunTime;
    }

    private static void AssignResult(TExecution execution, JobExecutionResult<TJob> result) {
        execution.State = result.State;
        execution.EndTime = result.EndTime;
        execution.RecentError = result.Error;
        execution.LeaseExpireTime = null;
        execution.SettlementState = null;
        execution.SettlementEndTime = null;
        execution.SettlementError = null;
        execution.SettlementJobState = null;
        AssignOriginalProgress(execution, null);
        execution.SettlementRecentRunTime = null;
        execution.SettlementRecentError = null;
        execution.SettlementNextRunTime = null;
    }

    private static bool OwnsProjection(TExecution execution, TJob? persisted, TJob projection, bool recovered) {
        if (persisted is null || persisted.ScheduleVersion != execution.ScheduleVersion) return false;

        var current = ProgressOf(persisted);
        var projected = ProgressOf(projection);
        if (!recovered) return current == projected;
        if (ReadOriginalProgress(execution) is not { } original) return false;

        // Sequential settlement can commit the projection before writing the pending occurrence.
        return current == original || (current == projected && persisted.RecentError == projection.RecentError);
    }

    private static JobProgress ProgressOf(TJob job) => new(job.State, job.RecentRunTime, job.NextRunTime);

    private static JobProgress? ReadOriginalProgress(TExecution execution) =>
        execution.SettlementOriginalJobState is { } state
            ? new(state, execution.SettlementOriginalRecentRunTime, execution.SettlementOriginalNextRunTime)
            : null;

    private static void AssignOriginalProgress(TExecution execution, JobProgress? progress) {
        execution.SettlementOriginalJobState = progress?.State;
        execution.SettlementOriginalRecentRunTime = progress?.Recent;
        execution.SettlementOriginalNextRunTime = progress?.Next;
    }

    private readonly record struct JobProgress(JobState State, DateTime? Recent, DateTime? Next);

    private static void Project(TJob job, JobExecutionResult<TJob> result, DateTime now,
        SchedulingHandlerSupport<TJob, TExecution> support, int replayed) {
        job.RecentRunTime = result.EndTime;
        job.RecentError = result.State == ExecutionState.Failed ? result.Error : null;

        var recurring = job.ScheduleType is ScheduleType.Cron or ScheduleType.Periodic;
        if (!recurring) {
            job.State = result.State == ExecutionState.Failed ? JobState.Failed : JobState.Completed;
            job.NextRunTime = null;
            return;
        }

        if (result.State == ExecutionState.Failed) {
            job.State = JobState.Active;
        }

        if (job.State != JobState.Active) {
            return;
        }

        if (ComputeNextRunTime(job, now) is not { } due) {
            job.NextRunTime = null;
            return;
        }

        var options = support.Scheduler.Options.Value;
        job.NextRunTime = MissedFireWindow.Resolve(
            job, due, now, options.MissedFirePolicy, options.MaxMissedWalk, replayed);
    }

    private static DateTime? ComputeNextRunTime(TJob job, DateTime now) {
        if (job.ScheduleType == ScheduleType.Periodic && job is { NextRunTime: not null, IntervalTicks: not null }) {
            return job.NextRunTime.Value.AddTicks(job.IntervalTicks.Value);
        }

        return ScheduleDefinitionMapper.ToDefinition(job).GetNextRunTime(job.NextRunTime ?? now);
    }

    private static async Task<TJob?> FindJobAsync(
        IRepository<TJob> jobs,
        TExecution        execution,
        TJob              job,
        CancellationToken ct
    ) {
        var identity = job.CanonicalName ?? job.Name ?? execution.Job;
        if (string.IsNullOrWhiteSpace(identity)) {
            return null;
        }

        return await jobs.FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == identity || row.Name == identity), ct, new(IgnoreCache: true));
    }

    private static int Replayed(SchedulingHandlerSupport<TJob, TExecution> support, TJob job) {
        var key = job.CanonicalName ?? job.Name;
        return key is not null && support.Scheduler.Entries.TryGetValue(key, out var entry)
            ? entry.ReplayedMisses
            : 0;
    }

    private readonly record struct SettlementState(SettlementOutcome Outcome, TJob? Rearmed, int Replayed);
}
