#nullable enable

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Models;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Flow.Scheduling.Runtime;

/// <summary>
///     Scheduled job that fires a BPMN timer catch through the unkeyed Flow event request handler.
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

    private readonly IServiceProvider _services;

    public FlowTimerJob(IServiceProvider services) {
        _services = services;
    }

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, CancellationToken ct) {
        var firing = FlowTimerBinding.FromVariables(context.Variables);
        if (context.Job is not { Length: > 0 } job) {
            throw FlowTimerRegistration<TJob>.Stale(firing.Process, firing.Element);
        }

        var version = context.Execution?.ScheduleVersion ?? Guid.Empty;
        await using var scope = _services.CreateAsyncScope();
        var binding = await FlowTimerRegistration<TJob>.LoadAsync(
            scope.ServiceProvider, job, version, firing.Process, firing.Element, null, ct);
        if (firing != binding) {
            throw FlowTimerRegistration<TJob>.Stale(binding.Process, binding.Element);
        }

        var serializerOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        await dispatcher.SendAsync<RunEventRequest, ProcessSnapshot>(
            new(binding.Process, binding.Token, binding.ReadTimer(serializerOptions), Payload: null) {
                Registration = new(job, version, binding.Element),
            }, ct);
    }

    #endregion
}
