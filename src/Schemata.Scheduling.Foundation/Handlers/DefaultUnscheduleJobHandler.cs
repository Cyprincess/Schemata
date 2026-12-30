using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class DefaultUnscheduleJobHandler<TJob, TExecution>(SchedulingHandlerSupport<TJob, TExecution> support)
    : IRequestHandler<UnscheduleJobRequest, Unit>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<Unit> HandleAsync(UnscheduleJobRequest request, AdviceContext advice, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(request);
        await UnscheduleCoreAsync(request.JobCanonicalName, outer: null, advice.ServiceProvider, ct, request.Expected);
        return Unit.Value;
    }

    internal async Task UnscheduleCoreAsync(
        string            jobCanonicalName,
        IUnitOfWork?      outer,
        IServiceProvider  callingScope,
        CancellationToken ct,
        ScheduleRevision? expected = null
    ) {
        var scheduler = support.Scheduler;
        var context   = await MessageContexts.CaptureAsync(callingScope, ct);
        var runner    = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();

        if (outer is not null) {
            await WriteAsync(callingScope, ct, null);
        } else {
            await SchedulingRetry.WriteAsync(rolledBack => runner.RunAsync(context,
                (provider, token) => WriteAsync(provider, token, rolledBack), ct).AsTask(),
                scheduler.Time, scheduler.Options.Value.RetryJitterFactor, ct);
        }

        async ValueTask<Unit> WriteAsync(IServiceProvider provider, CancellationToken token, Action? rolledBack) {
            var jobs  = provider.GetRequiredService<IRepository<TJob>>();
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            IUnitOfWork  transaction;
            IUnitOfWork? owned = null;
            if (outer is not null) {
                transaction = outer;
                jobs.Join(transaction);
            } else {
                owned       = SchedulingRetry.BeginWrite(jobs, null, rolledBack);
                transaction = owned;
            }
            await using var ownedTransaction = owned;
            if (owned is not null && rolledBack is not null) owned.AddRollbackSink(rolledBack);
            if (!store.TryJoin(transaction)) {
                throw new FailedPreconditionException("The execution store cannot join the unschedule transaction.");
            }
            var persisted = await jobs.FirstOrDefaultAsync(
                query => query.Where(job => job.CanonicalName == jobCanonicalName
                                         || job.Name == jobCanonicalName), token, new(IgnoreCache: true));
            if (expected is { } revision && revision != (persisted is null ? default : new(persisted.Uid, persisted.ScheduleVersion))) {
                throw new ScheduleRevisionConflictException();
            }

            var canonical       = persisted?.CanonicalName ?? jobCanonicalName;
            var scheduleVersion = persisted?.ScheduleVersion ?? Guid.Empty;
            TJob? paused = null;
            if (persisted is { State: JobState.Active or JobState.Completed }) {
                persisted.State           = JobState.Paused;
                persisted.ScheduleVersion = Guid.NewGuid();
                if (await provider.GetRequiredService<IResourceMutation<TJob>>()
                    .UpdateAsync(persisted, transaction, ct: token) != MutationResult.Applied) {
                    throw new FailedPreconditionException("Required schedule cancellation was not applied.");
                }
                paused = persisted;
            }
            // Without a job-row CAS, a concurrent replacement can publish a new generation
            // between the job lookup and the pending execution query.
            await support.CancelPendingAsync(canonical, paused is null ? scheduleVersion : null, store, token);
            if (paused is not null) {
                transaction.AddCommitSink(CommitOrders.Domain, _ => support.RefreshTimerAsync(paused));
                transaction.AddCommitSink(CommitOrders.Domain, _ => support.NotifyUnscheduledAsync(paused, CancellationToken.None));
            }
            if (ownedTransaction is not null) await transaction.CommitAsync(token);

            return Unit.Value;
        }
    }
}
