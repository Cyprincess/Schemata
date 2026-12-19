using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Implements <see cref="IActorReminders" /> by translating its <see cref="TimeSpan" /> delay
///     into a one-time job scheduled through <see cref="IScheduler{TJob,TExecution}" />, fired
///     by <see cref="ActorReminderJob{TJob}" />. Reminders keep the durable schedule's default
///     <see cref="SchemataJob.Replay" /> (<see langword="true" />) so a reminder due while the
///     process was down still fires on restart, matching <see cref="IActorReminders" />'s "survives
///     process restarts" contract.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class ActorReminders<TJob, TExecution>(
    IServiceProvider services,
    TimeProvider? time = null
) : IActorReminders
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IActorReminders Members

    public async Task<ActorReminder> ScheduleAsync(
        ActorId target, IMessage payload, TimeSpan delay, string reminderName, CancellationToken ct = default
    ) {
        ArgumentException.ThrowIfNullOrWhiteSpace(reminderName);
        var scheduler = RequireScheduler();
        var jobRegistry = services.GetRequiredService<IScheduledJobRegistry>();
        var payloadType = payload.GetType();
        var job = new TJob {
            Key    = ReminderKey(target, reminderName),
            JobKey = jobRegistry.ResolveKey(typeof(ActorReminderJob<TJob>)),
            State  = JobState.Active,
        };
        ScheduleDefinitionMapper.ApplyToJob(new OneTimeSchedule(_time.GetUtcNow().UtcDateTime + delay), job, _time);

        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var variables = new Dictionary<string, string?> {
            [ActorSchedulingConstants.ReminderVariables.ActorType]   = target.Type,
            [ActorSchedulingConstants.ReminderVariables.ActorKey]    = target.Key,
            [ActorSchedulingConstants.ReminderVariables.PayloadType] = payloadType.FullName,
            [ActorSchedulingConstants.ReminderVariables.PayloadJson] = JsonSerializer.Serialize(payload, payloadType, serializerOptions),
        };

        await scheduler.ScheduleAsync(job, variables, ct);
        if (job.CanonicalName is null) {
            throw new FailedPreconditionException("The actor reminder schedule was not persisted.");
        }
        return new(target, reminderName);
    }

    public async Task CancelAsync(ActorReminder reminder, CancellationToken ct = default) {
        var (target, reminderName) = reminder;
        ArgumentException.ThrowIfNullOrWhiteSpace(reminderName);
        var scheduler = RequireScheduler();
        var repository = services.GetRequiredService<IRepository<TJob>>();
        var key = ReminderKey(target, reminderName);
        var job = await repository.FirstOrDefaultAsync<TJob>(
            q => q.Where(job => job.JobKey == ActorReminderJob<TJob>.JobKey && job.Key == key), ct, new(IgnoreCache: true));
        if (job is { CanonicalName: { } canonical }) await scheduler.UnscheduleAsync(canonical, ct);
    }

    #endregion

    private IScheduler<TJob, TExecution> RequireScheduler() =>
        services.GetService<IScheduler<TJob, TExecution>>()
        ?? throw new FailedPreconditionException("Durable actor reminders require a scheduler in the invoking service boundary.");

    private static string ReminderKey(ActorId target, string reminderName) =>
        "actor-reminder:" + JsonSerializer.Serialize(new ActorReminderKey(target.Type, target.Key, reminderName));
}
