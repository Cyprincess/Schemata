using System;
using System.Collections.Generic;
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
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Fires a durable actor reminder armed by <c>ActorReminders&lt;TJob,TExecution&gt;</c>: reconstructs the
///     target <see cref="ActorId" /> and the serialized payload from
///     <see cref="JobContext.Variables" />, then delivers it through <c>IActorRef.TellAsync</c>. A
///     single registered job type serves every reminder - what changes per fire travels entirely in
///     the variables <c>ActorReminders&lt;TJob,TExecution&gt;</c> wrote when it scheduled this occurrence.
/// </summary>
[ScheduledJob(JobKey)]
public sealed class ActorReminderJob(IActorSystem actors, IServiceProvider services) : IScheduledJob
{
    static ActorReminderJob() {
        LocalizedMessageFormatter.Register(ActorResources.ResourceManager);
    }

    /// <summary>Stable scheduler key persisted on every actor-reminder job and execution row.</summary>
    public const string JobKey = "schemata.actor.reminder";

    /// <summary>Variable key carrying the target <see cref="ActorId.Type" />.</summary>
    internal const string ActorTypeVariable = "actorType";

    /// <summary>Variable key carrying the target <see cref="ActorId.Key" />.</summary>
    internal const string ActorKeyVariable = "actorKey";

    /// <summary>Variable key carrying the payload's <see cref="Type.FullName" />, resolved back through <see cref="AppDomainTypeCache" />.</summary>
    internal const string PayloadTypeVariable = "payloadType";

    /// <summary>Variable key carrying the payload serialized with <see cref="SchemataJson.Default" />.</summary>
    internal const string PayloadJsonVariable = "payloadJson";

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, CancellationToken ct) {
        var target  = new ActorId(RequireVariable(context, ActorTypeVariable), RequireVariable(context, ActorKeyVariable));
        var payload = DeserializePayload(context);

        var messageContext = context.Execution?.MessageContext is { } captured
            ? new MessageContext(captured)
            : await MessageContexts.CaptureAsync(services, ct);

        var actor = await actors.GetAsync(target);
        await actor.TellAsync(services, payload, messageContext, ct);
    }

    #endregion

    private IMessage DeserializePayload(JobContext context) {
        var typeName = RequireVariable(context, PayloadTypeVariable);
        var payloadType = AppDomainTypeCache.GetType(typeName)
            ?? throw new FailedPreconditionException(
                ActorResources.ACTOR_REMINDER_PAYLOAD_TYPE_UNRESOLVED,
                new Dictionary<string, string?> { ["type"] = typeName });

        var json = RequireVariable(context, PayloadJsonVariable);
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
