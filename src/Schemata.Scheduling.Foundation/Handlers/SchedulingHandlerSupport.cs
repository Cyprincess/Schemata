using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class SchedulingHandlerSupport<TJob, TExecution>(DefaultScheduler<TJob, TExecution> scheduler)
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    static SchedulingHandlerSupport() {
        SchedulingLocalization.EnsureRegistered();
    }

    internal DefaultScheduler<TJob, TExecution> Scheduler => scheduler;

    internal async Task ReplacePendingExecutionAsync(
        TJob                               job,
        IRepository<TExecution>            executions,
        IServiceProvider                   services,
        IUnitOfWork                        transaction,
        CancellationToken                  ct
    ) {
        var pending = await executions.ListAsync(query => query.Where(execution => execution.Job == job.CanonicalName
            && execution.State == ExecutionState.Pending), ct, new(IgnoreCache: true)).ToListAsync(ct);
        if (pending.Count == 1 && pending[0].ScheduleVersion == job.ScheduleVersion
            && pending[0].StartTime == job.NextRunTime) return;
        var mutation = services.GetRequiredService<IResourceMutation<TExecution>>();
        foreach (var execution in pending) {
            execution.State = ExecutionState.Cancelled;
            execution.EndTime = scheduler.Time.GetUtcNow().UtcDateTime;
            if (await mutation.UpdateAsync(execution, transaction, ct: ct) != MutationResult.Applied)
                throw new FailedPreconditionException("Pending execution replacement was not applied.");
        }
        if (job.NextRunTime is { } due) {
            if (await mutation.CreateAsync(new TExecution {
                Job = job.CanonicalName, JobKey = job.JobKey, ArgsJson = job.ArgsJson,
                Subject = job.Subject,
                MessageContext = job.MessageContext is null ? null : new(job.MessageContext),
                ScheduleVersion = job.ScheduleVersion,
                Variables = job.Variables is null ? null : new Dictionary<string, string?>(job.Variables),
                State = ExecutionState.Pending, StartTime = due,
            }, transaction, ct) != MutationResult.Applied)
                throw new FailedPreconditionException("Pending execution creation was not applied.");
        }
    }

    internal async Task CancelPendingAsync(
        string                  jobCanonical,
        Guid?                   scheduleVersion,
        IRepository<TExecution> executions,
        IServiceProvider        services,
        IUnitOfWork             transaction,
        CancellationToken       ct
    ) {

        var now    = scheduler.Time.GetUtcNow().UtcDateTime;
        var future = new List<TExecution>();
        await foreach (var row in executions.ListAsync(
                           query => query.Where(execution => execution.Job == jobCanonical
                                                          && (scheduleVersion == null || execution.ScheduleVersion == scheduleVersion)
                                                          && execution.State == ExecutionState.Pending), ct, new(IgnoreCache: true))) {
            future.Add(row);
        }

        var mutation = services.GetRequiredService<IResourceMutation<TExecution>>();
        foreach (var row in future) {
            row.State   = ExecutionState.Cancelled;
            row.EndTime = now;
            if (await mutation.UpdateAsync(row, transaction, ct: ct) != MutationResult.Applied)
                throw new FailedPreconditionException("Pending execution cancellation was not applied.");
        }

    }

    internal async Task NotifyScheduledAsync(TJob job, CancellationToken ct) {
        var context = new MessageContext(job.MessageContext ?? new());
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(context, async (provider, token) => {
        var observers = provider.GetServices<IJobLifecycleObserver>().ToList();

        foreach (var observer in observers) {
            try {
                await observer.OnScheduledAsync(job, ct);
            } catch (Exception ex) {
                scheduler.Logger?.LogWarning(
                    ex, "IJobLifecycleObserver.OnScheduledAsync threw for job '{JobName}'.", job.Name);
            }
        }
        return true;
        }, ct);
    }

    internal async Task NotifyUnscheduledAsync(TJob job, CancellationToken ct) {
        var context = new MessageContext(job.MessageContext ?? new());
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(context, async (provider, token) => {
        var observers = provider.GetServices<IJobLifecycleObserver>().ToList();

        foreach (var observer in observers) {
            try {
                await observer.OnUnscheduledAsync(job, ct);
            } catch (Exception ex) {
                scheduler.Logger?.LogWarning(
                    ex, "IJobLifecycleObserver.OnUnscheduledAsync threw for job '{JobName}'.", job.Name);
            }
        }
        return true;
        }, ct);
    }

    /// <summary>
    ///     Persists the execution row. A write the mutation declined to apply vetoes the trigger
    ///     with <c>FAILED_PRECONDITION</c>: the caller then neither signals the dispatcher, arms a
    ///     timer, nor returns an addressable execution.
    /// </summary>
    internal async Task PersistExecutionAsync(TExecution execution, CancellationToken ct) {
        var context = new MessageContext(execution.MessageContext ?? new());
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(context, async (provider, token) => {
            var mutation = provider.GetRequiredService<IResourceMutation<TExecution>>();
            if (await mutation.CreateAsync(execution, null, ct) != MutationResult.Applied) {
                throw SchemataResourceErrors.PreconditionFailed<TExecution>(execution.CanonicalName,
                    description: "A blocked execution creation vetoes the trigger.");
            }
        return true;
        }, ct);
    }


    internal async Task RefreshTimerAsync(TJob job, int replayedMisses = -1) {
        if (job.CanonicalName is not { } key) return;

        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        var context = new MessageContext(job.MessageContext ?? new());
        await runner.RunAsync(context, async (provider, token) => {
            var jobs = provider.GetRequiredService<IRepository<TJob>>();
            while (true) {
                scheduler.Entries.TryGetValue(key, out var observed);
                var version = job.ScheduleVersion;
                var state = job.State;
                var due = job.NextRunTime;
                var uid = job.Uid;
                if (!await jobs.AnyAsync(q => q.Where(row => row.Uid == uid && row.ScheduleVersion == version
                      && row.State == state && row.NextRunTime == due), token, new(IgnoreCache: true))) return false;

                // Recheck the in-memory entry after reading persistence: a newer commit may have
                // reached its timer callback while this callback was awaiting the database.
                if (await UpdateTimerAsync(job, replayedMisses, key, entries =>
                        entries.TryGetValue(key, out var current)
                            ? ReferenceEquals(current, observed)
                            : observed is null)) return true;
            }
        }, CancellationToken.None);
    }

    /// <summary>Installs a timer for an independently addressable execution.</summary>
    /// <param name="job">Job whose next occurrence the timer signals.</param>
    /// <param name="replayedMisses">
    ///     Replay count carried by the caller, or <c>-1</c> to adopt the count of the entry being
    ///     replaced. The count keeps the <see cref="MissedFirePolicy.FireAll" /> missed-occurrence
    ///     walk capped across re-arms.
    /// </param>
    /// <param name="timerKey">Persisted execution identity for one-shot fires without a job resource.</param>
    internal async Task ArmOneShotTimerAsync(TJob job, int replayedMisses = -1, string? timerKey = null) {
        var key = timerKey ?? job.CanonicalName ?? job.Name;
        if (!string.IsNullOrWhiteSpace(key)) await UpdateTimerAsync(job, replayedMisses, key, null);
    }

    private async Task<bool> UpdateTimerAsync(TJob job, int replayedMisses, string key,
        Func<IReadOnlyDictionary<string, DefaultScheduler<TJob,TExecution>.ScheduledEntry>, bool>? stillCurrent) {
        var count = replayedMisses;
        DefaultScheduler<TJob, TExecution>.ScheduledEntry entry;
        await scheduler.Gate.WaitAsync();
        try {
            if (scheduler.IsStopped) return true;
            if (stillCurrent is not null && !stillCurrent(scheduler.Entries)) return false;

            if (scheduler.Entries.TryRemove(key, out var existing)) {
                if (count < 0) {
                    count = existing.ReplayedMisses;
                }

                await existing.Cts.CancelAsync();
                existing.Cts.Dispose();
            }
            if (job.State != JobState.Active || job.NextRunTime is null) return true;

            count = Math.Max(0, count);
            entry                  = new(job, new(), job.NextRunTime <= scheduler.Time.GetUtcNow().UtcDateTime ? count + 1 : 0, key);
            scheduler.Entries[key] = entry;
        } finally {
            scheduler.Gate.Release();
        }

        StartTimer(entry);
        return true;
    }

    internal void StartTimer(DefaultScheduler<TJob, TExecution>.ScheduledEntry entry) {
        var due = entry.Job.NextRunTime;
        if (due is null) {
            return;
        }

        _ = SignalWhenDueAsync();

        async Task SignalWhenDueAsync() {
            try {
                await DefaultScheduler<TJob, TExecution>.DelayUntilAsync(due.Value, scheduler.Time, entry.Token);
                if (!entry.Token.IsCancellationRequested) {
                    scheduler.SignalDispatcher();
                    ReleaseCompletedEntry(entry);
                }
            } catch (OperationCanceledException) when (entry.Token.IsCancellationRequested) {
                // Unscheduling and shutdown retire the timer.
            }
        }
    }

    // A one-time entry owns exactly one fire; once its signal is delivered it serves no further
    // completion path and retaining it would leak the job row and cancellation source for the
    // scheduler's lifetime. Recurring entries stay resident so each re-arm inherits the
    // missed-fire replay count. Remove-if-value keeps a stale timer from retiring a replacement
    // generation: only the callback whose entry is still the registered one disposes anything.
    private void ReleaseCompletedEntry(DefaultScheduler<TJob, TExecution>.ScheduledEntry entry) {
        if (entry.Job.ScheduleType is not ScheduleType.OneTime || entry.Key is null) {
            return;
        }

        if (((ICollection<KeyValuePair<string, DefaultScheduler<TJob, TExecution>.ScheduledEntry>>)scheduler.Entries).Remove(new(entry.Key, entry))) {
            entry.Cts.Dispose();
        }
    }

}
