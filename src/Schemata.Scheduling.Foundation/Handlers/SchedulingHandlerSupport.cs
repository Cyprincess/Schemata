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
using Schemata.Dispatch;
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

    internal static MessageContext BindJobContext(IServiceProvider services, TJob job) {
        var saved = new MessageContext(job.MessageContext ?? new());
        return services.GetRequiredService<IMessageExecutionScopeFactory>().BindToCurrentScope(services, saved);
    }

    internal async Task ReplacePendingExecutionAsync(
        TJob job, IJobExecutionStore<TJob, TExecution> store, CancellationToken ct, Guid? settling = null
    ) {
        var canonical = job.CanonicalName
                     ?? throw new InvalidOperationException("The schedule has no canonical job identity.");
        var due = job.NextRunTime;
        var running = false;
        TExecution? pending = null;
        List<TExecution>? obsolete = null;
        await foreach (var row in store.ListActiveOccurrencesAsync(canonical, null, ct)) {
            if (row.Uid == settling) continue;

            var sameSlot = row.ScheduleVersion == job.ScheduleVersion && row.OccurrenceTime == due;
            if (row.State == ExecutionState.Running) {
                running |= sameSlot;
            } else if (row.State == ExecutionState.Pending) {
                if (sameSlot && !running && pending is null) pending = row;
                else (obsolete ??= []).Add(row);
            }
        }

        if (running && pending is not null) (obsolete ??= []).Add(pending);
        if (obsolete is not null) {
            var now = scheduler.Time.GetUtcNow().UtcDateTime;
            foreach (var execution in obsolete) {
                execution.State = ExecutionState.Cancelled;
                execution.EndTime = now;
                if (!await store.TrySettleAsync(execution, ct))
                    throw new FailedPreconditionException("Pending execution replacement was not applied.");
            }
        }

        if (running || pending is not null || due is not { } start) return;
        if (await store.CreateAsync(new TExecution {
            Job = canonical, JobKey = job.JobKey, ArgsJson = job.ArgsJson,
            Subject = job.Subject,
            MessageContext = job.MessageContext is null ? null : new(job.MessageContext),
            ScheduleVersion = job.ScheduleVersion,
            Variables = job.Variables is null ? null : new Dictionary<string, string?>(job.Variables),
            State = ExecutionState.Pending, StartTime = start, OccurrenceTime = start,
        }, ct) != MutationResult.Applied)
            throw new FailedPreconditionException("Pending execution creation was not applied.");
    }

    internal async Task CancelPendingAsync(
        string jobCanonical, Guid? scheduleVersion, IJobExecutionStore<TJob, TExecution> store, CancellationToken ct
    ) {
        var now = scheduler.Time.GetUtcNow().UtcDateTime;
        var future = await store.ListActiveOccurrencesAsync(jobCanonical, scheduleVersion, ct)
            .Where(row => row.State == ExecutionState.Pending).ToListAsync(ct);
        foreach (var row in future) {
            row.State   = ExecutionState.Cancelled;
            row.EndTime = now;
            if (!await store.TrySettleAsync(row, ct))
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
                await observer.OnScheduledAsync(job, token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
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
                await observer.OnUnscheduledAsync(job, token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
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
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            if (await store.CreateAsync(execution, token) != MutationResult.Applied) {
                throw SchemataResourceErrors.PreconditionFailed<TExecution>(execution.CanonicalName,
                    description: "A blocked execution creation vetoes the trigger.");
            }
        return true;
        }, ct);
    }


    internal async Task<bool> RefreshTimerAsync(TJob job, int replayedMisses = -1) {
        if (job.CanonicalName is not { } key) return false;

        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        var context = new MessageContext(job.MessageContext ?? new());
        return await runner.RunAsync(context, async (provider, token) => {
            var jobs = provider.GetRequiredService<IRepository<TJob>>();
            var version = job.ScheduleVersion;
            var state = job.State;
            var due = job.NextRunTime;
            var uid = job.Uid;
            while (true) {
                scheduler.Entries.TryGetValue(key, out var observed);
                if (!await IsCurrentAsync()) return false;

                // A newer commit may have reached its timer callback during the first read.
                var updated = await UpdateTimerAsync(job, replayedMisses, key, () =>
                        scheduler.Entries.TryGetValue(key, out var current)
                            ? ReferenceEquals(current, observed)
                            : observed is null,
                    IsCurrentAsync);
                if (updated is { } armed) return armed;
            }

            ValueTask<bool> IsCurrentAsync() => jobs.AnyAsync(q => q.Where(row => row.Uid == uid
                && row.ScheduleVersion == version && row.State == state && row.NextRunTime == due),
                token, new(IgnoreCache: true));
        }, CancellationToken.None);
    }

    internal async Task ArmOneShotTimerAsync(TJob job, TExecution execution) {
        var key = execution.CanonicalName;
        if (string.IsNullOrWhiteSpace(key)) return;
        await UpdateTimerAsync(job, 0, key, validate: () => IsPendingAsync(execution), executionUid: execution.Uid);
    }

    private ValueTask<bool> IsPendingAsync(TExecution execution) {
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        return runner.RunAsync(new MessageContext(execution.MessageContext ?? new()), async (provider, token) => {
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            return await store.FindAsync(execution.Uid, token) is { State: ExecutionState.Pending };
        }, CancellationToken.None);
    }

    internal Task RetireExecutionTimerAsync(TExecution execution) =>
        RetireTimerAsync(execution.CanonicalName, entry => entry.ExecutionUid == execution.Uid);

    internal Task RetireOccurrenceTimerAsync(TJob job, DateTime? occurrence) =>
        RetireTimerAsync(job.CanonicalName, entry => entry.ExecutionUid is null && entry.Job.Uid == job.Uid
            && entry.Job.ScheduleVersion == job.ScheduleVersion && entry.Job.NextRunTime == occurrence);

    private async Task RetireTimerAsync(
        string? key, Func<DefaultScheduler<TJob, TExecution>.ScheduledEntry, bool> ownsTimer
    ) {
        if (key is null || !scheduler.Entries.TryGetValue(key, out var entry) || !ownsTimer(entry)) return;
        if (RemoveEntry(key, entry)) await entry.CancelAsync();
    }

    private bool RemoveEntry(string key, DefaultScheduler<TJob, TExecution>.ScheduledEntry entry) =>
        scheduler.Entries.TryRemove(new KeyValuePair<string, DefaultScheduler<TJob, TExecution>.ScheduledEntry>(key, entry));

    private async Task<bool?> UpdateTimerAsync(TJob job, int replayedMisses, string key,
        Func<bool>? canReplace = null, Func<ValueTask<bool>>? validate = null, Guid? executionUid = null) {
        var count = replayedMisses;
        DefaultScheduler<TJob, TExecution>.ScheduledEntry entry;
        await scheduler.Gate.WaitAsync();
        try {
            if (scheduler.IsStopped) return false;
            if (canReplace is not null && !canReplace()) return null;

            if (scheduler.Entries.TryRemove(key, out var existing)) {
                if (count < 0) {
                    count = existing.ReplayedMisses;
                }

                await existing.CancelAsync();
            }
            if (job.State != JobState.Active || job.NextRunTime is null) return true;

            count = Math.Max(0, count);
            entry = new(job, new(), job.NextRunTime <= scheduler.Time.GetUtcNow().UtcDateTime ? count + 1 : 0,
                key, executionUid);
            scheduler.Entries[key] = entry;
        } finally {
            scheduler.Gate.Release();
        }

        if (validate is not null) {
            // Recheck after publication in case retirement ran while the entry was absent.
            var current = false;
            try {
                current = await validate();
            } finally {
                if (!current && RemoveEntry(key, entry)) await entry.CancelAsync();
            }

            if (!current || entry.Token.IsCancellationRequested) return false;
        }

        StartTimer(entry);
        return !entry.Token.IsCancellationRequested;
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
                // Retirement may race the due-time signal.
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

        if (RemoveEntry(entry.Key, entry)) {
            entry.Cts.Dispose();
        }
    }

}
