using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Fires a durable actor reminder armed by <c>ActorReminders&lt;TJob,TExecution&gt;</c>: reconstructs the
///     target <see cref="ActorId" /> and the serialized payload from
///     <see cref="JobContext.Variables" />, then delivers it through <c>IActorRef.TellAsync</c>. A
///     single registered job type serves every reminder - what changes per fire travels entirely in
///     the variables <c>ActorReminders&lt;TJob,TExecution&gt;</c> wrote when it scheduled this occurrence.
/// </summary>
/// <typeparam name="TJob">The persisted scheduler registration type for this reminder.</typeparam>
[ScheduledJob(JobKey)]
public sealed class ActorReminderJob<TJob>(IActorSystem actors, IRepository<TJob> jobs, IServiceProvider services) : IScheduledJob
    where TJob : SchemataJob
{
    static ActorReminderJob() {
        LocalizedMessageFormatter.Register(ActorResources.ResourceManager);
    }

    /// <summary>Stable scheduler key persisted on every actor-reminder job and execution row.</summary>
    public const string JobKey = "schemata.actor.reminder";

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, CancellationToken ct) {
        if (context is not { Job: { } name, Execution.ScheduleVersion: var version }
         || !await jobs.AnyAsync(query => query.Where(job => job.CanonicalName == name
                    && job.JobKey == JobKey && job.State == JobState.Active && job.ScheduleVersion == version),
                ct, new(IgnoreCache: true))) {
            return;
        }

        var target = new ActorId(
            RequireVariable(context, ActorSchedulingConstants.ReminderVariables.ActorType),
            RequireVariable(context, ActorSchedulingConstants.ReminderVariables.ActorKey));
        var payload = DeserializePayload(context);

        var messageContext = context.Execution?.MessageContext is { } captured
            ? new MessageContext(captured)
            : await MessageContexts.CaptureAsync(services, ct);

        var actor = await actors.GetAsync(target);
        await actor.TellAsync(services, payload, messageContext, ct);
    }

    #endregion

    private IMessage DeserializePayload(JobContext context) {
        var typeName = RequireVariable(context, ActorSchedulingConstants.ReminderVariables.PayloadType);
        var payloadType = AppDomainTypeCache.GetType(typeName)
            ?? throw new FailedPreconditionException(
                ActorResources.ACTOR_REMINDER_PAYLOAD_TYPE_UNRESOLVED,
                new Dictionary<string, string?> { ["type"] = typeName });

        var json = RequireVariable(context, ActorSchedulingConstants.ReminderVariables.PayloadJson);
        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return JsonSerializer.Deserialize(json, payloadType, serializerOptions) as IMessage
            ?? throw new FailedPreconditionException(
                ActorResources.ACTOR_REMINDER_PAYLOAD_DESERIALIZE_FAILED,
                new Dictionary<string, string?> { ["type"] = typeName });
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
