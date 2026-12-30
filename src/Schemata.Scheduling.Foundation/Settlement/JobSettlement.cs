using System;
using System.Linq;
using System.Runtime.ExceptionServices;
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

    public Task<SettlementOutcome> SettleAsync(
        JobExecutionLease<TJob, TExecution> lease,
        JobExecutionResult<TJob>?           result,
        CancellationToken                   ct = default
    ) => lease.TransitionAsync(
        (services, store, token) => SettleCoreAsync(lease, services, store, lease.Execution, result, token), ct);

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

    private static async Task<SettlementOutcome> SettleCoreAsync(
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
        if (execution.OccurrenceTime is null) {
            if (execution.SettlementState is null) {
                Project(result.Job, result, support.Scheduler.Time.GetUtcNow().UtcDateTime, support, 0);
                AssignEnvelope(execution, result);
                if (!await store.TryStageSettlementAsync(execution, ct)) {
                    return new(false, false, new AbortedException());
                }
            }

            var settled = await lease.RecoverAsync(
                (_, current, token) => SettleExecutionAsync(current, execution, result, token), ct);
            if (settled && execution.JobKey is not null) await support.RetireExecutionTimerAsync(execution);
            return new(settled, true, null);
        }

        var jobs = services.GetRequiredService<IRepository<TJob>>();
        await using (var unit = jobs.Begin()) {
            if (store.TryJoin(unit)) {
                return await SettleAtomicAsync(lease, services, jobs, store, unit, execution, result, support, ct);
            }
        }

        var (outcome, timerJob, replayed) = await lease.RecoverAsync(
            (fresh, current, token) => SettleSequentialAsync(lease, fresh, current, execution, result, token), ct);
        if (outcome.ExecutionSettled && timerJob is not null) {
            await CompleteTimerAsync(support, services, timerJob, execution.OccurrenceTime, replayed);
        }
        return outcome;
    }

    private static async Task CompleteTimerAsync(
        SchedulingHandlerSupport<TJob, TExecution> support, IServiceProvider services, TJob job, DateTime? occurrence, int replayed
    ) {
        if (job.State == JobState.Active && job.NextRunTime is not null) {
            job.MessageContext = new(SchedulingHandlerSupport<TJob, TExecution>.BindJobContext(services, job).Items);
            if (await support.RefreshTimerAsync(job, replayed)) {
                await support.NotifyScheduledAsync(job, CancellationToken.None);
            }
        } else {
            await support.RetireOccurrenceTimerAsync(job, occurrence);
        }
    }

    internal static async Task<bool> CancelAsync(IServiceProvider services, IJobExecutionStore<TJob, TExecution> store,
        TExecution execution, DateTime now, Action signal, CancellationToken ct) {
        if (execution.OccurrenceTime is null) {
            AssignResult(execution, ExecutionState.Cancelled, now, null);
            var timer = execution.JobKey is null ? null : services.GetService<SchedulingHandlerSupport<TJob, TExecution>>();
            var committed = false;
            try {
                if (!await store.TrySettleAsync(execution, ct, onCommitted: () => {
                    committed = true;
                    signal();
                })) return false;
            } catch (Exception error) when (committed && timer is not null) {
                try {
                    await timer.RetireExecutionTimerAsync(execution);
                } catch (Exception cleanup) {
                    throw new AggregateException(error, cleanup);
                }
                throw;
            }

            if (timer is not null) await timer.RetireExecutionTimerAsync(execution);
            return true;
        }

        var support = services.GetRequiredService<SchedulingHandlerSupport<TJob, TExecution>>();
        var jobs = services.GetRequiredService<IRepository<TJob>>();
        await using var unit = jobs.Begin();
        if (!store.TryJoin(unit)) {
            throw new FailedPreconditionException("The execution store cannot join occurrence cancellation.");
        }
        var job = await FindJobAsync(jobs, execution, null, ct) ?? new TJob();
        var outcome = await SettleAtomicAsync(null, services, jobs, store, unit, execution,
            new(job, ExecutionState.Cancelled, now, null), support, ct, signal);
        if (outcome.Failure is { } failure && failure is not AbortedException) {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return outcome.ExecutionSettled;
    }

    private static async Task<SettlementOutcome> SettleAtomicAsync(
        JobExecutionLease<TJob, TExecution>? lease,
        IServiceProvider                     services,
        IRepository<TJob>                    jobs,
        IJobExecutionStore<TJob, TExecution> store,
        IUnitOfWork                          unit,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        SchedulingHandlerSupport<TJob, TExecution> support,
        CancellationToken                    ct,
        Action?                              signal = null
    ) {
        var now = support.Scheduler.Time.GetUtcNow().UtcDateTime;
        var mutation = services.GetRequiredService<IResourceMutation<TJob>>();
        var replayed = 0;
        var commitEntered = false;
        var rolledBack = false;
        var original = ReadOriginalProgress(execution);
        var expiry = execution.LeaseExpireTime;
        var timestamp = execution.Timestamp;
        var recentError = execution.RecentError;
        var recovered = lease is not null && execution.SettlementState is not null;
        var projected = false;

        try {
            var persisted = lease is null
                ? result.Job.CanonicalName is null ? null : result.Job
                : await FindJobAsync(jobs, execution, result.Job, ct);
            var owned = OwnsProjection(execution, persisted, result.Job, recovered);
            replayed = recovered ? -1 : owned && persisted is not null ? Replayed(support, persisted) : 0;
            if (!recovered) {
                original = owned && persisted is not null ? ProgressOf(persisted) : null;
                AssignOriginalProgress(execution, original);
                if (owned) {
                    Project(result.Job, result, now, support, replayed);
                }
                AssignEnvelope(execution, result);
                projected = true;
            }

            if (owned && persisted is not null) {
                CopyResult(result.Job, persisted);

                if (await mutation.UpdateAsync(persisted, unit, ct: ct) != MutationResult.Applied) {
                    throw new FailedPreconditionException("Job settlement was not applied.");
                }
            }

            // Enlist the claim snapshot before the occurrence query can track another instance of its row.
            if (!await SettleExecutionAsync(store, execution, result, ct, signal)) {
                throw new AbortedException("The terminal execution write was not applied.");
            }

            if (owned && persisted is not null) {
                if (persisted is { State: JobState.Active, NextRunTime: not null }) {
                    await support.ReplacePendingExecutionAsync(persisted, store, ct, execution.Uid);
                }

                unit.AddCommitSink(CommitOrders.Domain, _ =>
                    CompleteTimerAsync(support, services, persisted, execution.OccurrenceTime, replayed));
            }
            unit.AddRollbackSink(() => rolledBack = true);
            commitEntered = true;
            await unit.CommitAsync(ct);
            return new(true, true, null);
        } catch (Exception error) when (error is not OperationCanceledException) {
            if (commitEntered && !rolledBack) throw;
            if (!commitEntered) {
                try {
                    await unit.RollbackAsync(ct);
                } catch (Exception rollback) {
                    throw new AggregateException(error, rollback);
                }
            }

            if (lease is null) return new(false, false, error);

            execution.LeaseExpireTime = expiry;
            execution.Timestamp = timestamp;
            execution.RecentError = recentError;
            if (!recovered && !projected) {
                original = result.Job.ScheduleVersion == execution.ScheduleVersion
                    && result.Job.State == JobState.Active && result.Job.NextRunTime == execution.OccurrenceTime
                    ? ProgressOf(result.Job)
                    : null;
                Project(result.Job, result, now, support, Replayed(support, result.Job));
            }
            AssignOriginalProgress(execution, original);
            return await RecoverEnvelopeAsync(lease, execution, result, error, ct);
        }
    }

    private static async Task<(SettlementOutcome Outcome, TJob? TimerJob, int Replayed)> SettleSequentialAsync(
        JobExecutionLease<TJob, TExecution>  lease,
        IServiceProvider                     services,
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        CancellationToken                    ct
    ) {
        var support = services.GetRequiredService<SchedulingHandlerSupport<TJob, TExecution>>();
        var jobs = services.GetRequiredService<IRepository<TJob>>();
        var now = support.Scheduler.Time.GetUtcNow().UtcDateTime;
        var mutation = services.GetRequiredService<IResourceMutation<TJob>>();
        var persisted = await FindJobAsync(jobs, execution, result.Job, ct);
        var recovered = execution.SettlementState is not null;
        var owned = OwnsProjection(execution, persisted, result.Job, recovered);
        var replayed = recovered ? -1 : owned && persisted is not null ? Replayed(support, persisted) : 0;
        if (!recovered) {
            AssignOriginalProgress(execution, owned && persisted is not null ? ProgressOf(persisted) : null);
            if (owned) {
                Project(result.Job, result, now, support, replayed);
            }
            AssignEnvelope(execution, result);
            if (!await store.TryStageSettlementAsync(execution, ct)) {
                return (new(false, false, new AbortedException()), null, 0);
            }
        }

        if (owned && persisted is not null) {
            CopyResult(result.Job, persisted);
            await using (var unit = jobs.Begin()) {
                if (await mutation.UpdateAsync(persisted, unit, ct: ct) != MutationResult.Applied) {
                    await unit.RollbackAsync(ct);
                    return (new(false, false, new FailedPreconditionException("Job settlement was not applied.")), null, 0);
                }
                await unit.CommitAsync(ct);
            }

            if (persisted.State == JobState.Active && persisted.NextRunTime is not null) {
                try {
                    await support.ReplacePendingExecutionAsync(persisted, store, ct, execution.Uid);
                } catch (Exception error) when (error is not OperationCanceledException) {
                    return (new(false, false, error), null, 0);
                }
            }
        }

        var settled = await lease.RecoverAsync(
            (_, current, token) => SettleExecutionAsync(current, execution, result, token), ct);
        return (new(settled, true, null), owned ? persisted : null, replayed);
    }

    private static async Task<SettlementOutcome> RecoverEnvelopeAsync(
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
            return new(false, false, outcome);
        } catch (Exception error) when (error is not OperationCanceledException) {
            return new(false, false, new AggregateException(failure, error));
        }
    }

    private static Task<bool> SettleExecutionAsync(
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        JobExecutionResult<TJob>             result,
        CancellationToken                    ct,
        Action?                              onCommitted = null
    ) {
        AssignResult(execution, result.State, result.EndTime, result.Error);
        return store.TrySettleAsync(execution, ct, onCommitted);
    }

    private static void AssignEnvelope(TExecution execution, JobExecutionResult<TJob> result) {
        var retired = execution.OccurrenceTime is not null && execution.SettlementOriginalJobState is null;
        execution.SettlementState = result.State;
        execution.SettlementEndTime = result.EndTime;
        execution.SettlementError = result.Error;
        execution.SettlementJobState = result.Job.State;
        execution.SettlementRecentRunTime = retired ? result.EndTime : result.Job.RecentRunTime;
        execution.SettlementRecentError = retired ? RecentErrorOf(result) : result.Job.RecentError;
        execution.SettlementNextRunTime = result.Job.NextRunTime;
    }

    private static void AssignResult(TExecution execution, ExecutionState state, DateTime end, string? error) {
        execution.State = state;
        execution.EndTime = end;
        execution.RecentError = error;
        execution.LeaseExpireTime = null;
        ClearEnvelope(execution);
    }

    private static void ClearEnvelope(TExecution execution) {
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
        if (persisted is null || persisted.ScheduleVersion != execution.ScheduleVersion
            || execution.OccurrenceTime is not { } occurrence) return false;

        var current = ProgressOf(persisted);
        var projected = ProgressOf(projection);
        if (!recovered) return current.State == JobState.Active && current.Next == occurrence && current == projected;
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

    private static string? RecentErrorOf(JobExecutionResult<TJob> result) =>
        result.State == ExecutionState.Failed ? result.Error : null;

    private static void Project(TJob job, JobExecutionResult<TJob> result, DateTime now,
        SchedulingHandlerSupport<TJob, TExecution> support, int replayed) {
        job.RecentRunTime = result.EndTime;
        job.RecentError = RecentErrorOf(result);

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
        TJob?             job,
        CancellationToken ct
    ) {
        var identity = job?.CanonicalName ?? job?.Name ?? execution.Job;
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
}
