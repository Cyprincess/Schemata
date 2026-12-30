using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Handlers;

internal sealed class DefaultTriggerJobHandler<TJob, TExecution>(SchedulingHandlerSupport<TJob, TExecution> support)
    : IRequestHandler<TriggerJobRequest<TExecution>, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<TExecution> HandleAsync(TriggerJobRequest<TExecution> request, AdviceContext advice, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        var scheduler = support.Scheduler;
        if (scheduler.IsStopped) {
            throw new InvalidOperationException("Scheduler is stopped; TriggerAsync is not accepting new fires.");
        }

        if (string.IsNullOrWhiteSpace(request.JobKey)) {
            throw new FailedPreconditionException("TriggerJobRequest requires a registered job key.");
        }

        var registry = advice.ServiceProvider.GetRequiredService<IScheduledJobRegistry>();
        if (registry.Resolve(request.JobKey) is null) {
            throw new FailedPreconditionException($"Job key '{request.JobKey}' is not registered.");
        }

        var input     = request.Input;
        var variables = ToDictionary(input.Variables);
        var captured  = await MessageContexts.CaptureAsync(advice.ServiceProvider, ct);
        var job = new TJob {
            MessageContext = new(captured.Items),
            CanonicalName  = input.Job,
            JobKey         = request.JobKey,
            ArgsJson       = input.ArgsJson,
            ScheduleType   = ScheduleType.OneTime,
            NextRunTime    = scheduler.Time.GetUtcNow().UtcDateTime,
            Replay         = false,
            State          = JobState.Active,
            Variables      = variables,
        };

        if (!string.IsNullOrWhiteSpace(input.Job)) {
            var message = new MessageContext(job.MessageContext);
            var runner  = scheduler.Services.GetRequiredService<IMessageExecutionScopeRunner>();
            await runner.RunAsync(message, async (provider, token) => {
                var jobs = provider.GetRequiredService<IRepository<TJob>>();
                var persisted = await jobs.FirstOrDefaultAsync(
                    query => query.Where(row => row.CanonicalName == input.Job || row.Name == input.Job),
                    token, new(IgnoreCache: true));
                if (persisted is not null) {
                    if (!string.IsNullOrWhiteSpace(persisted.JobKey)
                     && !string.Equals(persisted.JobKey, request.JobKey, StringComparison.Ordinal)) {
                        throw new FailedPreconditionException(
                            $"Persisted job '{persisted.CanonicalName ?? persisted.Name}' is registered under key '{persisted.JobKey}', not '{request.JobKey}'.");
                    }

                    job.ScheduleVersion = persisted.ScheduleVersion;
                    job.CanonicalName   = persisted.CanonicalName;
                    job.Subject         = persisted.Subject;
                    // The fire restores the stored job's captured context through the execution row,
                    // matching the durable fires that never see the trigger caller's ambient scope.
                    if (persisted.MessageContext is not null) {
                        job.MessageContext = new(persisted.MessageContext);
                    }
                }
                return true;
            }, ct);
        }

        var startTime = input.StartTime ?? scheduler.Time.GetUtcNow().UtcDateTime;
        job.NextRunTime = startTime;
        var execution = BuildExecution(job, input, request.JobKey, variables, startTime);

        await support.PersistExecutionAsync(execution, ct);

        if (execution.StartTime <= scheduler.Time.GetUtcNow().UtcDateTime) {
            scheduler.SignalDispatcher();
        } else {
            await support.ArmOneShotTimerAsync(job, execution);
        }

        return execution;
    }

    private static Dictionary<string, string?> ToDictionary(KeyValuePair<string, string?>[]? pairs) {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (pairs is null) {
            return result;
        }

        foreach (var (key, value) in pairs) {
            result[key] = value;
        }

        return result;
    }

    private static TExecution BuildExecution(
        TJob                        job,
        JobTriggerInput             input,
        string                      jobKey,
        Dictionary<string, string?> variables,
        DateTime                    startTime
    ) {
        return new() {
            MessageContext  = job.MessageContext is null ? null : new(job.MessageContext),
            Uid             = input.ExecutionUid.GetValueOrDefault(),
            Job             = job.CanonicalName,
            Subject         = input.Subject ?? job.Subject,
            ScheduleVersion = job.ScheduleVersion,
            Method          = input.Method,
            JobKey          = jobKey,
            ArgsJson        = input.ArgsJson ?? job.ArgsJson,
            Variables       = new(variables, StringComparer.Ordinal),
            State           = ExecutionState.Pending,
            StartTime       = startTime,
        };
    }
}
