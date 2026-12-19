using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Settlement;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Abstractions.Advisors;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class DefaultScheduleJobHandler<TJob, TExecution>(SchedulingHandlerSupport<TJob, TExecution> support, IServiceProvider services)
    : IRequestHandler<ScheduleJobRequest<TJob>, Unit>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<Unit> HandleAsync(ScheduleJobRequest<TJob> request, AdviceContext context, CancellationToken ct = default) {
        request.Job.MessageContext = new((await MessageContexts.CaptureAsync(services, ct)).Items);
        request.Job.ScheduleVersion = Guid.NewGuid();
        if (request.ReplaceVariables) {
            request.Job.Variables = request.Variables is null
                ? null
                : new Dictionary<string, string?>(request.Variables);
        }

        await ScheduleCoreAsync(request.Job, ct, null, request.UnitOfWork);
        return Unit.Value;
    }

    internal async Task ScheduleCoreAsync(TJob job, CancellationToken ct, Guid? recoveryVersion, IUnitOfWork? outer = null) {
        var scheduler = support.Scheduler;
        var context = new MessageContext(job.MessageContext ?? new());
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
        var requestedDue = job.NextRunTime;
        var replayedMisses = 0;

        var scheduled = outer is not null
            ? await WriteAsync(services, ct, null)
            : await SchedulingRetry.WriteAsync(rolledBack => runner.RunAsync(context,
                (provider, token) => WriteAsync(provider, token, rolledBack), ct).AsTask(),
                                               scheduler.Time, scheduler.Options.Value.RetryJitterFactor, ct);
        if (scheduled && outer is null) {
            await support.RefreshTimerAsync(job, replayedMisses);
            await support.NotifyScheduledAsync(job, ct);
        }

        async ValueTask<bool> WriteAsync(IServiceProvider provider, CancellationToken token, Action? rolledBack) {
            job.NextRunTime = requestedDue;
            var jobs = provider.GetRequiredService<IRepository<TJob>>();
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            var name = job.CanonicalName ?? job.Name;
            IUnitOfWork transaction;
            IUnitOfWork? owned = null;
            if (outer is not null) {
                transaction = outer;
                jobs.Join(outer);
            } else {
                var isolation = recoveryVersion is null && (job.Key is not null || !string.IsNullOrWhiteSpace(name))
                    ? IsolationLevel.Serializable : (IsolationLevel?)null;
                owned = SchedulingRetry.BeginWrite(jobs, isolation, rolledBack);
                transaction = owned;
            }
            await using var ownedTransaction = owned;
            if (owned is not null && rolledBack is not null) owned.AddRollbackSink(rolledBack);
            var persisted = job.Key is { } slot
                ? await jobs.FirstOrDefaultAsync(query => query.Where(row => row.Key == slot), token, new(IgnoreCache: true))
                : string.IsNullOrWhiteSpace(name)
                    ? null
                    : await jobs.FirstOrDefaultAsync(
                        query => query.Where(row => row.CanonicalName == name || row.Name == name), token, new(IgnoreCache: true));
            if (recoveryVersion is { } version
                && (persisted is null || persisted.State != JobState.Active || persisted.ScheduleVersion != version
                    || persisted.NextRunTime != requestedDue)) {
                return false;
            }
            var key = persisted?.CanonicalName ?? name;
            replayedMisses = 0;
            await scheduler.Gate.WaitAsync(token);
            try {
                if (scheduler.IsStopped) {
                    if (outer is not null) throw new FailedPreconditionException("Scheduling is stopped.");
                    return false;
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

            if (job.NextRunTime is { } next) {
                var options = scheduler.Options.Value;
                job.NextRunTime = MissedFireWindow.Resolve(
                    job, next, scheduler.Time.GetUtcNow().UtcDateTime, options.MissedFirePolicy, options.MaxMissedWalk, replayedMisses);
            }
            var mutation = provider.GetRequiredService<IResourceMutation<TJob>>();
            if (persisted is null) {
                if (await mutation.CreateAsync(job, transaction, token) != MutationResult.Applied) {
                    throw new FailedPreconditionException("Required schedule creation was not applied.");
                }
            } else {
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
            }

            await support.ReplacePendingExecutionAsync(job, store, token);
            if (ownedTransaction is not null) {
                await transaction.CommitAsync(token);
            } else {
                transaction.AddCommitSink(CommitOrders.Domain, _ => support.RefreshTimerAsync(job, replayedMisses));
                transaction.AddCommitSink(CommitOrders.Domain, token => support.NotifyScheduledAsync(job, token));
            }
            return true;
        }
    }

}
