using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Runtime;

public sealed partial class DefaultScheduler<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct)
        where TJobType : class, IScheduledJob {
        ArgumentNullException.ThrowIfNull(context);
        var request = BuildTriggerRequest(context, ResolveTriggerKey<TJobType>(_services, context));
        var message = await MessageContexts.CaptureAsync(_services, ct);
        var runner  = _services.GetRequiredService<IMessageExecutionScopeRunner>();
        var execution = await runner.RunAsync(message, async (services, token) => {
            var dispatcher = services.GetRequiredService<IRequestDispatcher>();
            return await dispatcher.SendAsync<TriggerJobRequest<TExecution>, TExecution>(request, token);
        }, ct);
        return ApplyTriggerResult(context, execution);
    }

    public async Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct)
        where TJobType : class, IScheduledJob {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);
        return await ExecuteTriggerAsync(context, ResolveTriggerKey<TJobType>(parent.ServiceProvider, context), parent, ct);
    }

    public Task<TExecution> TriggerAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);
        var jobKey = context.JobKey;
        if (string.IsNullOrWhiteSpace(jobKey)) {
            throw new InvalidOperationException("A runtime fire requires a registered job key.");
        }

        return ExecuteTriggerAsync(context, jobKey, parent, ct);
    }

    private static async Task<TExecution> ExecuteTriggerAsync(JobContext context, string jobKey, AdviceContext parent, CancellationToken ct) {
        var request   = BuildTriggerRequest(context, jobKey);
        var executor  = parent.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var execution = await executor.ExecuteAsync<TriggerJobRequest<TExecution>, TExecution>(request, parent, ct);
        return ApplyTriggerResult(context, execution);
    }

    public async Task RescheduleAsync(TJob job, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(job);
        var message = new MessageContext(job.MessageContext ?? new());
        var runner  = _services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(message, async (services, token) => {
            var executor = services.GetRequiredService<IRequestExecutor>();
            await executor.StartAsync<RescheduleJobRequest<TJob>, Unit>(new(job), services, token);
            return Unit.Value;
        }, ct);
    }

    private static string ResolveTriggerKey<TJobType>(IServiceProvider provider, JobContext context)
        where TJobType : class, IScheduledJob {
        var registry = provider.GetRequiredService<IScheduledJobRegistry>();
        var jobKey   = registry.ResolveKey(typeof(TJobType));
        if (string.IsNullOrWhiteSpace(jobKey)) {
            throw new InvalidOperationException($"Scheduled job type '{typeof(TJobType).FullName}' is not registered.");
        }

        if (!string.IsNullOrWhiteSpace(context.JobKey) && !string.Equals(context.JobKey, jobKey, StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                $"JobContext.JobKey '{context.JobKey}' does not match registered key '{jobKey}' for '{typeof(TJobType).FullName}'.");
        }

        return jobKey;
    }

    private static TriggerJobRequest<TExecution> BuildTriggerRequest(JobContext context, string jobKey) {
        var variables = context.Variables is { Count: > 0 }
            ? context.Variables.ToArray()
            : Array.Empty<KeyValuePair<string, string?>>();

        var input = new JobTriggerInput(
            context.Job,
            context.Subject,
            variables,
            context.ExecutionUid,
            context.StartTime,
            context.Method,
            context.ArgsJson);

        return new(jobKey, input);
    }

    private static TExecution ApplyTriggerResult(JobContext context, TExecution? execution) {
        if (execution is null) {
            throw new InvalidOperationException("Trigger command did not return an execution row.");
        }

        context.Job          = execution.Job;
        context.JobKey       = execution.JobKey;
        context.ExecutionUid = execution.Uid;
        context.StartTime    = execution.StartTime;
        context.Execution    = execution;
        return execution;
    }
}
