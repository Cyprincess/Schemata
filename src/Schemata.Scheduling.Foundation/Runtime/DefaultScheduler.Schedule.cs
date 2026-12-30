using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Runtime;

public sealed partial class DefaultScheduler<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    internal static async Task DelayUntilAsync(DateTime due, TimeProvider time, CancellationToken ct) {
        for (var remaining = due - time.GetUtcNow().UtcDateTime; remaining > TimeSpan.Zero;
             remaining = due - time.GetUtcNow().UtcDateTime) {
            // Timer resolution can round a callback down to before the durable occurrence is due.
            var ticks = Math.Clamp(remaining.Ticks, TimeSpan.TicksPerMillisecond, SchedulingRetry.MaxTimerDelay.Ticks);
            await Task.Delay(TimeSpan.FromTicks(ticks), time, ct);
        }
    }

    public Task ScheduleAsync(TJob job, CancellationToken ct) {
        return SchedulePublicAsync(job, null, replaceVariables: false, ct);
    }

    public Task ScheduleAsync(TJob job, IReadOnlyDictionary<string, string?>? variables, CancellationToken ct) {
        return SchedulePublicAsync(job, variables, replaceVariables: true, ct);
    }

    public async Task ScheduleAsync(TJob job, IReadOnlyDictionary<string, string?>? variables, AdviceContext parent, CancellationToken ct,
                                    ScheduleRevision? expected = null) {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(parent);
        var request  = BuildScheduleRequest(job, variables, replaceVariables: true, expected);
        var executor = parent.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var saved    = await executor.ExecuteAsync<ScheduleJobRequest<TJob>, TJob>(request, parent, ct);
        ApplyScheduleResult(job, saved);
    }

    public async Task UnscheduleAsync(string jobCanonical, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCanonical);
        var context = await MessageContexts.CaptureAsync(_services, ct);
        var runner  = _services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(context, async (services, token) => {
            var dispatcher = services.GetRequiredService<IRequestDispatcher>();
            await dispatcher.SendAsync<UnscheduleJobRequest, Unit>(new(jobCanonical), token);
            return Unit.Value;
        }, ct);
    }

    public async Task UnscheduleAsync(string jobCanonical, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null) {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCanonical);
        ArgumentNullException.ThrowIfNull(parent);
        var executor = parent.ServiceProvider.GetRequiredService<IRequestExecutor>();
        await executor.ExecuteAsync<UnscheduleJobRequest, Unit>(new(jobCanonical, expected), parent, ct);
    }

    private async Task SchedulePublicAsync(
        TJob                                  job,
        IReadOnlyDictionary<string, string?>? variables,
        bool                                  replaceVariables,
        CancellationToken                     ct
    ) {
        ArgumentNullException.ThrowIfNull(job);
        var request = BuildScheduleRequest(job, variables, replaceVariables);
        var context = await MessageContexts.CaptureAsync(_services, ct);
        var runner  = _services.GetRequiredService<IMessageExecutionScopeRunner>();
        var saved   = await runner.RunAsync(context, async (services, token) => {
            var dispatcher = services.GetRequiredService<IRequestDispatcher>();
            return await dispatcher.SendAsync<ScheduleJobRequest<TJob>, TJob>(request, token);
        }, ct);
        ApplyScheduleResult(job, saved);
    }

    private static ScheduleJobRequest<TJob> BuildScheduleRequest(
        TJob                                  job,
        IReadOnlyDictionary<string, string?>? variables,
        bool                                  replaceVariables,
        ScheduleRevision?                     expected = null
    ) {
        var pairs = replaceVariables ? variables?.ToArray() : null;
        return new(job, pairs, replaceVariables, expected);
    }

    internal static TJob CloneJob(TJob job) =>
        JsonSerializer.SerializeToElement(job, SchedulingWireJson.Options).Deserialize<TJob>(SchedulingWireJson.Options)
        ?? throw new InvalidOperationException("Schedule job cannot be cloned.");

    private static void ApplyScheduleResult(TJob target, TJob? saved) {
        if (saved is null) {
            throw new InvalidOperationException("Schedule command did not return a job row.");
        }

        target.Uid             = saved.Uid;
        target.Name            = saved.Name;
        target.CanonicalName   = saved.CanonicalName;
        target.Timestamp       = saved.Timestamp;
        target.ScheduleVersion = saved.ScheduleVersion;
        target.NextRunTime     = saved.NextRunTime;
    }
}
