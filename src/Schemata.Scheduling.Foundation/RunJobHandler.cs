using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation;

/// <summary>
///     AIP-136 <c>:run</c> handler for the host-defined persisted job and execution entities.
///     Returns the operation selected by the scheduler on the current execution side.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class RunJobHandler<TJob, TExecution>(
    IScheduler<TJob, TExecution> scheduler,
    IServiceProvider            services,
    IScheduledJobRegistry       registry)
    : IRequestHandler<RunJobRequest, Operation>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    static RunJobHandler() => SchedulingLocalization.EnsureRegistered();

    public async Task<Operation> HandleAsync(
        RunJobRequest     request,
        AdviceContext     advice,
        CancellationToken ct = default
    ) {
        var repository    = services.GetRequiredService<IRepository<TJob>>();
        var canonicalName = request.CanonicalName ?? string.Empty;
        var entity = await repository.FirstOrDefaultAsync(
            q => q.Where(r => r.Name == canonicalName || r.CanonicalName == canonicalName), ct,
            new QueryOptions(IgnoreSoftDelete: true));

        if (entity is null) {
            throw new NotFoundException(
                SchedulingResources.JOB_NOT_FOUND,
                new Dictionary<string, string?> { ["name"] = canonicalName });
        }

        if (string.IsNullOrWhiteSpace(entity.JobKey) || string.IsNullOrWhiteSpace(entity.CanonicalName)) {
            throw new FailedPreconditionException(
                SchedulingResources.JOB_NOT_RUNNABLE,
                new Dictionary<string, string?> { ["name"] = entity.CanonicalName });
        }

        var jobType = registry.Resolve(entity.JobKey);
        if (jobType is null) {
            throw new FailedPreconditionException(
                SchedulingResources.JOB_NOT_RUNNABLE,
                new Dictionary<string, string?> { ["name"] = entity.CanonicalName });
        }

        if (services.GetService(jobType) is null) {
            throw new FailedPreconditionException(
                SchedulingResources.JOB_NOT_RUNNABLE,
                new Dictionary<string, string?> { ["name"] = entity.CanonicalName });
        }

        var fire = new JobContext {
            Job = entity.CanonicalName,
            JobKey = entity.JobKey,
            Subject = entity.Subject,
            ArgsJson = entity.ArgsJson,
            Variables = MergeVariables(entity.Variables, request.Variables),
            ExecutionUid = Guid.NewGuid(),
        };
        return OperationMapper.FromExecution(await scheduler.TriggerAsync(fire, advice, ct));
    }

    private static Dictionary<string, string?> MergeVariables(
        Dictionary<string, string?>? stored,
        Dictionary<string, string?>? overrides
    ) {
        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (stored is not null) {
            foreach (var (key, value) in stored) {
                merged[key] = value;
            }
        }

        if (overrides is not null) {
            foreach (var (key, value) in overrides) {
                merged[key] = value;
            }
        }

        return merged;
    }
}
