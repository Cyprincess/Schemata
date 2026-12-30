#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Implements <see cref="IActorReminders" /> by scheduling durable one-time or periodic jobs
///     through a scheduling participant enlisted in the reminder bridge's unit of work, fired by
///     <see cref="ActorReminderJob{TJob}" />. Reminders keep <see cref="SchemataJob.Replay" />
///     enabled so due reminders still fire after a restart.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class ActorReminders<TJob, TExecution>(
    IServiceProvider             services,
    ActorReminderMessageRegistry messages,
    ActorReminderSlotLock        slotLock,
    TimeProvider?                time = null
) : IActorReminders
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IActorReminders Members

    public async Task<ActorReminder> ScheduleAsync(
        ActorId           target,
        IMessage          payload,
        TimeSpan          delay,
        string            reminderName,
        TimeSpan?         period = null,
        CancellationToken ct     = default
    ) {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(reminderName);
        if (delay < TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Reminder delay cannot be negative.");
        }

        if (period is { } interval && interval <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(period), period, "Reminder period must be positive.");
        }

        RequireScheduler();
        var payloadType = payload.GetType();
        var payloadKey  = messages.ResolveKey(payloadType);
        var payloadJson = JsonSerializer.Serialize(payload, payloadType, SchemataJson.Default);
        var slot        = new ActorReminder(target, reminderName);
        var due         = _time.GetUtcNow().UtcDateTime + delay;

        var job = new TJob {
            Key    = ActorReminderSlot.FormatKey(slot),
            State  = JobState.Active,
        };
        if (period is { } recurring) {
            ScheduleDefinitionMapper.ApplyToJob(new PeriodicSchedule(recurring, due), job, _time);
            job.NextRunTime = due;
        } else {
            ScheduleDefinitionMapper.ApplyToJob(new OneTimeSchedule(due), job, _time);
        }

        var variables = new Dictionary<string, string?> {
            [ActorSchedulingConstants.ReminderVariables.ActorType]   = target.Type,
            [ActorSchedulingConstants.ReminderVariables.ActorKey]    = target.Key,
            [ActorSchedulingConstants.ReminderVariables.PayloadKey]  = payloadKey,
            [ActorSchedulingConstants.ReminderVariables.PayloadJson] = payloadJson,
        };

        var context = await MessageContexts.CaptureAsync(services, ct);
        var runner = services.GetRequiredService<IMessageExecutionScopeRunner>();
        return await runner.RunAsync(context, async (provider, token) => {
            var registry = provider.GetRequiredService<IScheduledJobRegistry>();
            job.JobKey = registry.ResolveKey(typeof(ActorReminderJob<TJob>))
                ?? throw new FailedPreconditionException("The actor reminder job type is not registered.");
            var participant = provider.GetRequiredService<IScheduleTransaction<TJob, TExecution, IUnitOfWork>>();
            using var lease = await slotLock.AcquireAsync(slot, token);
            var repository = provider.GetRequiredService<IRepository<TJob>>();
            await using var transaction = repository.Begin(IsolationLevel.Serializable);
            transaction.AddCommitSink(CommitOrders.Repository, _ => {
                lease.Dispose();
                return Task.CompletedTask;
            });
            await participant.ScheduleAsync(job, variables, replaceVariables: true, transaction, token);
            await transaction.CommitAsync(token);
            if (job.CanonicalName is null) {
                throw new FailedPreconditionException("The actor reminder schedule was not persisted.");
            }

            return slot;
        }, ct);
    }

    public async Task CancelAsync(ActorReminder reminder, CancellationToken ct = default) {
        var (_, reminderName) = reminder;
        ArgumentException.ThrowIfNullOrWhiteSpace(reminderName);
        RequireScheduler();
        var key = ActorReminderSlot.FormatKey(reminder);

        var context = await MessageContexts.CaptureAsync(services, ct);
        var runner = services.GetRequiredService<IMessageExecutionScopeRunner>();
        await runner.RunAsync(context, async (provider, token) => {
            var registry = provider.GetRequiredService<IScheduledJobRegistry>();
            if (registry.ResolveKey(typeof(ActorReminderJob<TJob>)) is not { } jobKey) return false;

            using var lease = await slotLock.AcquireAsync(reminder, token);
            var repository = provider.GetRequiredService<IRepository<TJob>>();
            await using var transaction = repository.Begin(IsolationLevel.Serializable);
            var job = await repository.FirstOrDefaultAsync(
                q => q.Where(row => row.Key == key)
                      .Select(row => new { row.CanonicalName, row.JobKey }),
                token,
                new(IgnoreCache: true));
            if (job?.CanonicalName is not { } canonical
             || !string.Equals(job.JobKey, jobKey, StringComparison.Ordinal)) return false;

            var participant = provider.GetRequiredService<IScheduleTransaction<TJob, TExecution, IUnitOfWork>>();
            transaction.AddCommitSink(CommitOrders.Repository, _ => {
                lease.Dispose();
                return Task.CompletedTask;
            });
            await participant.UnscheduleAsync(canonical, transaction, token);
            await transaction.CommitAsync(token);
            return true;
        }, ct);
    }

    #endregion

    private void RequireScheduler() {
        if (services.GetService<IScheduler<TJob, TExecution>>() is null) {
            throw new FailedPreconditionException("Durable actor reminders require a scheduler in the invoking service boundary.");
        }
    }
}
