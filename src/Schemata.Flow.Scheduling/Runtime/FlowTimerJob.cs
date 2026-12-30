#nullable enable

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Flow.Scheduling.Runtime;

/// <summary>
///     Fires a BPMN timer catch as a child request of the Scheduling execution.
///     Only the registration's current generation may fire its bound catch.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
[ScheduledJob(JobKey)]
public sealed class FlowTimerJob<TJob> : IScheduledJob
    where TJob : SchemataJob, new()
{
    static FlowTimerJob() {
        FlowSchedulingLocalization.EnsureRegistered();
    }

    /// <summary>Stable scheduler key persisted on BPMN timer-catch job and execution rows.</summary>
    public const string JobKey = "schemata.flow.timer";

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);

        var firing = FlowTimerBinding.FromVariables(context.Variables);
        if (context.Job is not { Length: > 0 } job
         || context.Execution is not { OccurrenceTime: not null, Uid: var executionUid, ScheduleVersion: var version }
         || executionUid == Guid.Empty
         || version == Guid.Empty) {
            throw FlowTimerRegistration<TJob>.Stale(firing.Process, firing.Element);
        }

        var services = parent.ServiceProvider;
        var binding  = await FlowTimerRegistration<TJob>.LoadAsync(
            services, job, version, firing.Process, firing.Element, null, ct);
        if (firing != binding) {
            throw FlowTimerRegistration<TJob>.Stale(binding.Process, binding.Element);
        }

        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var executor          = services.GetRequiredService<IRequestExecutor>();
        await executor.ExecuteAsync<RunTimerRequest, ProcessSnapshot>(
            new(binding.Process, binding.Token, binding.Element, binding.ReadTimer(serializerOptions), job, version, executionUid),
            parent, ct);
    }

    #endregion
}
