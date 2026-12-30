using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Runtime;

internal sealed class ScheduleTransaction<TJob, TExecution>(
    DefaultScheduleJobHandler<TJob, TExecution>   schedule,
    DefaultUnscheduleJobHandler<TJob, TExecution> unschedule,
    IServiceProvider                              services
) : IScheduleTransaction<TJob, TExecution, IUnitOfWork>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task ScheduleAsync(
        TJob                                  job,
        IReadOnlyDictionary<string, string?>? variables,
        bool                                  replaceVariables,
        IUnitOfWork                           transaction,
        CancellationToken                     ct = default
    ) {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);

        job.MessageContext  = new((await MessageContexts.CaptureAsync(services, ct)).Items);
        job.ScheduleVersion = Guid.NewGuid();
        if (replaceVariables) {
            job.Variables = variables is null
                ? null
                : new Dictionary<string, string?>(variables, StringComparer.Ordinal);
        }

        await schedule.ScheduleCoreAsync(job, ct, recoveryVersion: null, outer: transaction, callingScope: services);
    }

    public Task UnscheduleAsync(string jobCanonicalName, IUnitOfWork transaction, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCanonicalName);
        ArgumentNullException.ThrowIfNull(transaction);
        return unschedule.UnscheduleCoreAsync(jobCanonicalName, transaction, services, ct);
    }
}
