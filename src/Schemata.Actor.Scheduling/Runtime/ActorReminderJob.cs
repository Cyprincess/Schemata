#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Fires a durable actor reminder armed by <c>ActorReminders&lt;TJob,TExecution&gt;</c>:
///     validates the live job registration, decodes the registered payload with
///     <see cref="SchemataJson.Default" />, and delivers through a logical
///     <see cref="IActorRef.TellReminderAsync" /> call in the restored execution scope.
/// </summary>
/// <typeparam name="TJob">The persisted scheduler registration type for this reminder.</typeparam>
[ScheduledJob(JobKey)]
public sealed class ActorReminderJob<TJob>(
    IActorSystem                 actors,
    IRepository<TJob>            jobs,
    ActorReminderMessageRegistry messages
) : IScheduledJob
    where TJob : SchemataJob
{
    /// <summary>Default scheduler key for actor reminders.</summary>
    public const string JobKey = "schemata.actor.reminder";

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);

        if (context is not { Job: { Length: > 0 } name, Execution.ScheduleVersion: var version }
         || version == Guid.Empty) {
            return;
        }

        var services = parent.ServiceProvider;
        var registry = services.GetRequiredService<IScheduledJobRegistry>();
        if (registry.ResolveKey(typeof(ActorReminderJob<TJob>)) is not { } jobKey) return;

        var row = await jobs.FirstOrDefaultAsync(
            query => query.Where(job => job.CanonicalName == name),
            ct,
            new(IgnoreCache: true));
        if (row is not { State: JobState.Active, CanonicalName: { Length: > 0 } canonical }
         || row.ScheduleVersion != version
         || !string.Equals(row.JobKey, jobKey, StringComparison.Ordinal)) {
            return;
        }

        if (!ActorReminderSlot.TryParseKey(row.Key, out var slot)) {
            return;
        }

        var target = new ActorId(
            RequireVariable(context, ActorSchedulingConstants.ReminderVariables.ActorType),
            RequireVariable(context, ActorSchedulingConstants.ReminderVariables.ActorKey));
        if (slot.Target != target) {
            return;
        }

        var payload        = DeserializePayload(context, messages);
        var messageContext = await MessageContexts.CaptureAsync(services, ct);

        var actor = await actors.GetAsync(target);
        var fire  = new ActorReminderFire(slot, canonical, row.ScheduleVersion);
        await actor.TellReminderAsync(services, payload, messageContext, fire, ct);
    }

    #endregion

    private static IMessage DeserializePayload(JobContext context, ActorReminderMessageRegistry registry) {
        var key  = RequireVariable(context, ActorSchedulingConstants.ReminderVariables.PayloadKey);
        var type = registry.ResolveType(key);
        var json = RequireVariable(context, ActorSchedulingConstants.ReminderVariables.PayloadJson);
        try {
            return JsonSerializer.Deserialize(json, type, SchemataJson.Default) as IMessage
                ?? throw new FailedPreconditionException(
                    ActorResources.ACTOR_REMINDER_PAYLOAD_DESERIALIZE_FAILED,
                    new Dictionary<string, string?> { ["type"] = key });
        } catch (JsonException ex) {
            throw new FailedPreconditionException(
                ActorResources.ACTOR_REMINDER_PAYLOAD_DESERIALIZE_FAILED,
                new Dictionary<string, string?> { ["type"] = key },
                ex);
        }
    }

    private static string RequireVariable(JobContext context, string name) {
        if (context.Variables.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)) {
            return value;
        }

        throw new FailedPreconditionException(
            ActorResources.ACTOR_REMINDER_VARIABLE_REQUIRED,
            new Dictionary<string, string?> { ["variable"] = name });
    }
}
