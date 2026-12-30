using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Foundation.Settlement;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class DefaultScheduleJobHandler<TJob, TExecution>(SchedulingHandlerSupport<TJob, TExecution> support, IServiceProvider services)
    : IRequestHandler<ScheduleJobRequest<TJob>, TJob>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<TJob> HandleAsync(ScheduleJobRequest<TJob> request, AdviceContext context, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Job);

        if (request.Job.JobKey is { } key
         && (string.IsNullOrWhiteSpace(key) || context.ServiceProvider.GetRequiredService<IScheduledJobRegistry>().Resolve(key) is null)) {
            throw new FailedPreconditionException($"Job key '{key}' is not registered.");
        }

        var work = DefaultScheduler<TJob, TExecution>.CloneJob(request.Job);
        work.MessageContext  = new((await MessageContexts.CaptureAsync(context.ServiceProvider, ct)).Items);
        work.ScheduleVersion = Guid.NewGuid();
        if (request.ReplaceVariables) {
            work.Variables = request.Variables is null
                ? null
                : ToDictionary(request.Variables);
        }

        var saved = await ScheduleCoreAsync(work, ct, recoveryVersion: null, outer: null, callingScope: context.ServiceProvider,
            expected: request.Expected);
        return saved ?? throw new FailedPreconditionException("Schedule operation did not complete.");
    }

    internal async Task<TJob?> ScheduleCoreAsync(
        TJob              job,
        CancellationToken ct,
        Guid?             recoveryVersion,
        IUnitOfWork?      outer        = null,
        IServiceProvider? callingScope = null,
        ScheduleRevision? expected = null
    ) {
        var scheduler      = support.Scheduler;
        var context        = recoveryVersion is not null && callingScope is not null
            ? SchedulingHandlerSupport<TJob, TExecution>.BindJobContext(callingScope, job)
            : new MessageContext(job.MessageContext ?? new());
        var runner         = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        var requestedDue   = job.NextRunTime;
        var replayedMisses = 0;

        var saved = outer is not null
            ? await WriteAsync(callingScope ?? services, ct, null)
            : await SchedulingRetry.WriteAsync(rolledBack => runner.RunAsync(context,
                (provider, token) => WriteAsync(provider, token, rolledBack), ct).AsTask(),
                                               scheduler.Time, scheduler.Options.Value.RetryJitterFactor, ct);
        if (saved is not null && outer is null) {
            await support.RefreshTimerAsync(saved, replayedMisses);
            await support.NotifyScheduledAsync(saved, ct);
        }

        return saved;

        async ValueTask<TJob?> WriteAsync(IServiceProvider provider, CancellationToken token, Action? rolledBack) {
            job.NextRunTime = requestedDue;
            var jobs  = provider.GetRequiredService<IRepository<TJob>>();
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            var name  = job.CanonicalName ?? job.Name;
            IUnitOfWork  transaction;
            IUnitOfWork? owned = null;
            if (outer is not null) {
                transaction = outer;
                jobs.Join(outer);
            } else {
                var isolation = recoveryVersion is null && (job.Key is not null || !string.IsNullOrWhiteSpace(name))
                    ? IsolationLevel.Serializable : (IsolationLevel?)null;
                owned       = SchedulingRetry.BeginWrite(jobs, isolation, rolledBack);
                transaction = owned;
            }
            await using var ownedTransaction = owned;
            if (owned is not null && rolledBack is not null) owned.AddRollbackSink(rolledBack);
            var persisted = await FindSlotAsync(jobs, job, token);
            if (expected is { } revision && revision != (persisted is null ? default : new(persisted.Uid, persisted.ScheduleVersion))) {
                throw new ScheduleRevisionConflictException();
            }
            if (recoveryVersion is { } version
                && (persisted is null || persisted.State != JobState.Active || persisted.ScheduleVersion != version
                    || persisted.NextRunTime != requestedDue)) {
                return null;
            }
            var key = persisted?.CanonicalName ?? name;
            replayedMisses = 0;
            await scheduler.Gate.WaitAsync(token);
            try {
                if (scheduler.IsStopped) {
                    if (recoveryVersion is null) throw new FailedPreconditionException("Scheduling is stopped.");
                    return null;
                }

                if (key is not null && scheduler.Entries.TryGetValue(key, out var existing)) {
                    replayedMisses = existing.ReplayedMisses;
                }
            } finally {
                scheduler.Gate.Release();
            }

            if (!store.TryJoin(transaction)) {
                throw new FailedPreconditionException("The execution store cannot join the schedule transaction.");
            }

            var mutation = provider.GetRequiredService<IResourceMutation<TJob>>();
            TJob result;
            if (persisted is null) {
                if (job.NextRunTime is { } next) {
                    var options = scheduler.Options.Value;
                    job.NextRunTime = MissedFireWindow.Resolve(
                        job, next, scheduler.Time.GetUtcNow().UtcDateTime, options.MissedFirePolicy, options.MaxMissedWalk, replayedMisses);
                }

                if (await mutation.CreateAsync(job, transaction, token) != MutationResult.Applied) {
                    throw new FailedPreconditionException("Required schedule creation was not applied.");
                }
                result = job;
            } else if (recoveryVersion is not null || (expected is null && HasUnchangedEffectiveDefinition(persisted, job)
                       && OrdinalItemsEqual(persisted.MessageContext, job.MessageContext))) {
                if (recoveryVersion is not null) {
                    persisted.MessageContext = new(SchedulingHandlerSupport<TJob, TExecution>.BindJobContext(provider, persisted).Items);
                }

                var previousDue = persisted.NextRunTime;
                if (previousDue is { } existingDue) {
                    var options = scheduler.Options.Value;
                    var resolvedDue = MissedFireWindow.Resolve(
                        persisted, existingDue, scheduler.Time.GetUtcNow().UtcDateTime, options.MissedFirePolicy, options.MaxMissedWalk, replayedMisses);
                    if (!UtcEqual(persisted.NextRunTime, resolvedDue)
                        && !await HasOwnedOccurrenceAsync(persisted, store, existingDue, token)) {
                        persisted.NextRunTime = resolvedDue;
                    }
                }
                // Recovery must check the job stamp even when it only adopts or replaces an occurrence.
                if (recoveryVersion is not null || !UtcEqual(previousDue, persisted.NextRunTime)) {
                    if (await mutation.UpdateAsync(persisted, transaction, ct: token) != MutationResult.Applied) {
                        throw new FailedPreconditionException("Required schedule update was not applied.");
                    }

                    var staged = job.Timestamp;
                    transaction.AddSavePreparation(() => job.Timestamp = persisted.Timestamp);
                    transaction.AddRollbackSink(() => job.Timestamp = staged);
                }

                job.Uid             = persisted.Uid;
                job.Name            = persisted.Name;
                job.CanonicalName   = persisted.CanonicalName;
                job.Timestamp       = persisted.Timestamp;
                job.ScheduleVersion = persisted.ScheduleVersion;
                job.NextRunTime     = persisted.NextRunTime;
                result              = persisted;
            } else {
                if (job.NextRunTime is { } next) {
                    var options = scheduler.Options.Value;
                    job.NextRunTime = MissedFireWindow.Resolve(
                        job, next, scheduler.Time.GetUtcNow().UtcDateTime, options.MissedFirePolicy, options.MaxMissedWalk, replayedMisses);
                }

                persisted.ScheduleVersion = job.ScheduleVersion;
                // Execution result fields belong to the settlement owner.
                persisted.Key          ??= job.Key;
                persisted.JobKey         = job.JobKey;
                persisted.ArgsJson       = job.ArgsJson;
                persisted.Subject        = job.Subject;
                persisted.ScheduleType   = job.ScheduleType;
                persisted.NextRunTime    = job.NextRunTime;
                persisted.IntervalTicks  = job.IntervalTicks;
                persisted.AnchorTime     = job.AnchorTime;
                persisted.CronExpression = job.CronExpression;
                persisted.Variables      = job.Variables;
                persisted.MessageContext = job.MessageContext;
                persisted.Replay         = job.Replay;
                persisted.State          = job.State;
                if (await mutation.UpdateAsync(persisted, transaction, ct: token) != MutationResult.Applied) {
                    throw new FailedPreconditionException("Required schedule update was not applied.");
                }
                job.Uid           = persisted.Uid;
                job.Name          = persisted.Name;
                job.CanonicalName = persisted.CanonicalName;
                // The rotated stamp is final only at the provider's write boundary; the preparation
                // projects it onto the caller-held job after rotation, and rollback restores the
                // staged value so a failed commit never surfaces an unpersisted stamp.
                var staged = job.Timestamp;
                transaction.AddSavePreparation(() => job.Timestamp = persisted.Timestamp);
                transaction.AddRollbackSink(() => job.Timestamp = staged);
                result = persisted;
            }

            await support.ReplacePendingExecutionAsync(result, store, token);
            if (ownedTransaction is not null) {
                await transaction.CommitAsync(token);
            } else {
                transaction.AddCommitSink(CommitOrders.Domain, _ => support.RefreshTimerAsync(result, replayedMisses));
                transaction.AddCommitSink(CommitOrders.Domain, token => support.NotifyScheduledAsync(result, token));
            }
            return result;
        }
    }

    internal static ValueTask<TJob?> FindSlotAsync(IRepository<TJob> jobs, TJob job, CancellationToken ct) {
        if (job.Key is { } slot) {
            return jobs.FirstOrDefaultAsync(query => query.Where(row => row.Key == slot), ct, new(IgnoreCache: true));
        }

        var name = job.CanonicalName ?? job.Name;
        return string.IsNullOrWhiteSpace(name) ? ValueTask.FromResult<TJob?>(null) : jobs.FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == name || row.Name == name), ct, new(IgnoreCache: true));
    }

    private static async Task<bool> HasOwnedOccurrenceAsync(
        TJob job, IJobExecutionStore<TJob, TExecution> store, DateTime due, CancellationToken ct
    ) {
        if (job.CanonicalName is not { } canonical) return false;
        return await store.ListActiveOccurrencesAsync(canonical, job.ScheduleVersion, ct)
            .AnyAsync(row => row.OccurrenceTime == due && (row.State == ExecutionState.Running || row.SettlementState is not null), ct);
    }

    internal static bool HasUnchangedEffectiveDefinition(TJob persisted, TJob incoming) {
        if (persisted.State != JobState.Active || incoming.State != JobState.Active) return false;
        if (incoming.Key is not null && !string.Equals(persisted.Key, incoming.Key, StringComparison.Ordinal)) return false;
        if (!string.Equals(persisted.JobKey, incoming.JobKey, StringComparison.Ordinal)) return false;
        if (!string.Equals(persisted.ArgsJson, incoming.ArgsJson, StringComparison.Ordinal)) return false;
        if (!string.Equals(persisted.Subject, incoming.Subject, StringComparison.Ordinal)) return false;
        if (persisted.ScheduleType != incoming.ScheduleType) return false;
        if (persisted.Replay != incoming.Replay) return false;
        if (!OrdinalItemsEqual(persisted.Variables, incoming.Variables)) return false;

        return persisted.ScheduleType switch {
            ScheduleType.OneTime  => UtcEqual(persisted.NextRunTime, incoming.NextRunTime),
            ScheduleType.Periodic => persisted.NextRunTime is not null
                                  && persisted.IntervalTicks == incoming.IntervalTicks
                                  && UtcEqual(persisted.AnchorTime, incoming.AnchorTime),
            ScheduleType.Cron     => persisted.NextRunTime is not null
                                  && string.Equals(persisted.CronExpression, incoming.CronExpression, StringComparison.Ordinal),
            var _                 => false,
        };
    }

    private static bool UtcEqual(DateTime? left, DateTime? right) {
        if (left is null && right is null) return true;
        if (left is not { } l || right is not { } r) return false;
        return NormalizeUtc(l) == NormalizeUtc(r);
    }

    private static DateTime NormalizeUtc(DateTime value) {
        return value.Kind switch {
            DateTimeKind.Utc   => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            var _              => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    private static bool OrdinalItemsEqual(Dictionary<string, string?>? left, Dictionary<string, string?>? right) {
        if (left is not { Count: > 0 }) return right is not { Count: > 0 };
        if (right is null || left.Count != right.Count) return false;
        var ordinal = ReferenceEquals(right.Comparer, StringComparer.Ordinal) || ReferenceEquals(right.Comparer, EqualityComparer<string>.Default)
            ? right
            : new Dictionary<string, string?>(right, StringComparer.Ordinal);
        foreach (var (key, value) in left) {
            if (!ordinal.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal)) {
                return false;
            }
        }
        return true;
    }

    private static Dictionary<string, string?> ToDictionary(KeyValuePair<string, string?>[] pairs) {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs) {
            result[key] = value;
        }
        return result;
    }
}
