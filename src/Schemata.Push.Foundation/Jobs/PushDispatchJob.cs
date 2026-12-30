using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Push.Foundation.Jobs;

/// <summary>
///     Scheduled job that executes one initial or per-target retry <see cref="PushDeliveryPlan" />
///     inside the scheduler's restored <see cref="AdviceContext" />. Reclaimed executions with
///     <c>Attempt &gt; 1</c> fail safely with an unknown-outcome error rather than re-sending.
/// </summary>
[ScheduledJob(JobKey)]
public sealed class PushDispatchJob : IScheduledJob
{
    /// <summary>Stable scheduler job key persisted on push job and execution rows.</summary>
    public const string JobKey = "schemata.push.send";

    private const string SendMethod = "send";

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);

        var execution = context.Execution ?? throw new InvalidOperationException("Missing push execution.");
        if (execution.Attempt > 1) {
            throw new InvalidOperationException("Push execution outcome is unknown.");
        }

        if (execution.Attempt != 1) {
            throw new InvalidOperationException("Missing push execution claim.");
        }

        var options = parent.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        PushDeliveryPlan? plan;
        try {
            plan = context.ArgsJson is { } json
                ? JsonSerializer.Deserialize<PushDeliveryPlan>(json, options)
                : null;
        } catch (JsonException) {
            throw new InvalidOperationException("Invalid push delivery plan.");
        }

        if (plan is null) {
            throw new InvalidOperationException("Invalid push delivery plan.");
        }

        ct.ThrowIfCancellationRequested();

        var executor = parent.ServiceProvider.GetRequiredService<IRequestExecutor>();
        PushReport report;
        try {
            report = await executor.ExecuteAsync<DeliverPushRequest, PushReport>(
                new(plan, context.Subject),
                parent,
                ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception) {
            throw new InvalidOperationException("Push execution failed.");
        }

        execution.Output = JsonSerializer.Serialize(report, options);
    }

    #endregion

    internal static async Task<Operation> SubmitAsync(
        IScheduler        scheduler,
        JobContext        fire,
        AdviceContext     parent,
        CancellationToken ct
    ) {
        var execution = await scheduler.TriggerAsync<PushDispatchJob>(fire, parent, ct);
        return OperationMapper.FromExecution(execution);
    }

    internal static JobContext PrepareSubmission(PushDeliveryPlan plan, DateTimeOffset due, string? subject, IServiceProvider services) {
        EnsureJobConfiguration(services);
        var options = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return new JobContext {
            Method    = SendMethod,
            Subject   = subject,
            ArgsJson  = JsonSerializer.Serialize<PushDeliveryPlan>(plan, options),
            StartTime = due.UtcDateTime,
        };
    }

    private static void EnsureJobConfiguration(IServiceProvider services) {
        var scheduling = services.GetService<IOptions<SchemataSchedulingOptions>>()?.Value;
        if (scheduling is null) {
            return;
        }

        foreach (var registration in scheduling.Jobs) {
            if (registration.JobType == typeof(PushDispatchJob) && registration.MaxAttempts > 1) {
                throw new InvalidOperationException(
                    "PushDispatchJob cannot be configured with MaxAttempts greater than 1.");
            }
        }
    }
}
