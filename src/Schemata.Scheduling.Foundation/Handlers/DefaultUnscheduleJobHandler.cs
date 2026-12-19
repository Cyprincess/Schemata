using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Abstractions.Advisors;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class DefaultUnscheduleJobHandler<TJob, TExecution>(SchedulingHandlerSupport<TJob, TExecution> support, IServiceProvider services)
    : IRequestHandler<UnscheduleJobRequest, Unit>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<Unit> HandleAsync(UnscheduleJobRequest request, AdviceContext advice, CancellationToken ct = default) {
        var scheduler = support.Scheduler;
        var context = await MessageContexts.CaptureAsync(services, ct);
        var runner = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();

        if (request.UnitOfWork is not null) {
            await WriteAsync(services, ct, null);
        } else {
            var job = await SchedulingRetry.WriteAsync(rolledBack => runner.RunAsync(context,
                (provider, token) => WriteAsync(provider, token, rolledBack), ct).AsTask(),
                                                       scheduler.Time, scheduler.Options.Value.RetryJitterFactor, ct);
            if (job is not null) await NotifyAsync(job, ct);
        }

        return Unit.Value;

        async ValueTask<TJob?> WriteAsync(IServiceProvider provider, CancellationToken token, Action? rolledBack) {
            var jobs = provider.GetRequiredService<IRepository<TJob>>();
            var store = provider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            IUnitOfWork transaction;
            IUnitOfWork? owned = null;
            if (request.UnitOfWork is not null) {
                transaction = request.UnitOfWork;
                jobs.Join(transaction);
            } else {
                owned = SchedulingRetry.BeginWrite(jobs, null, rolledBack);
                transaction = owned;
            }
            await using var ownedTransaction = owned;
            if (owned is not null && rolledBack is not null) owned.AddRollbackSink(rolledBack);
            if (!store.TryJoin(transaction)) {
                throw new FailedPreconditionException("The execution store cannot join the unschedule transaction.");
            }
            var persisted = await jobs.FirstOrDefaultAsync(
                query => query.Where(job => job.CanonicalName == request.JobCanonicalName
                                          || job.Name == request.JobCanonicalName), token, new(IgnoreCache: true));
            var canonical = persisted?.CanonicalName ?? request.JobCanonicalName;
            var scheduleVersion = persisted?.ScheduleVersion ?? Guid.Empty;
            TJob? paused = null;
            if (persisted is { State: JobState.Active }) {
                persisted.State = JobState.Paused;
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
            if (ownedTransaction is not null) {
                await transaction.CommitAsync(token);
            } else if (paused is not null) {
                transaction.AddCommitSink(CommitOrders.Domain, token => NotifyAsync(paused, token));
            }

            return paused;
        }

        async Task NotifyAsync(TJob paused, CancellationToken token) {
            await support.RefreshTimerAsync(paused);
            await support.NotifyUnscheduledAsync(paused, token);
        }
    }
}
