using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Runtime;

/// <summary>The per-turn <see cref="IActorContext" />: built fresh for every turn, disposed of - along with its scope - the moment the turn ends.</summary>
/// <typeparam name="TActor">The persisted actor-state entity type of the owning instance.</typeparam>
internal sealed class ActorTurnContext<TActor>(
    ActorId    self,   IServiceProvider services, CancellationToken stopping,
    IActorRef? sender, ActorInstance<TActor> owner, Guid   correlationId
) : IActorContext
    where TActor : SchemataActor, new()
{
    private object?    _recordedResponse;
    private Exception? _recordedFault;
    private bool       _replied;

    #region IActorContext Members

    public ActorId Self { get; } = self;

    public IServiceProvider Services { get; } = services;

    public CancellationToken Stopping { get; } = stopping;

    public IActorRef? Sender { get; } = sender;

    public Task<IActorRef> SpawnAsync(Props props) => owner.SpawnChildAsync(props, Services);

    public Task<ActorReminder> ScheduleAsync(IMessage message, TimeSpan delay, string reminderName, TimeSpan? period = null) {
        var reminders = Services.GetService<IActorReminders>()
                     ?? throw new FailedPreconditionException(
                            "IActorContext.ScheduleAsync requires the Actor.Scheduling capability: no IActorReminders is registered.");

        return reminders.ScheduleAsync(Self, message, delay, reminderName, period, Stopping);
    }

    public Task CancelReminderAsync(ActorReminder reminder) {
        var reminders = Services.GetService<IActorReminders>()
                     ?? throw new FailedPreconditionException(
                            "IActorContext.CancelReminderAsync requires the Actor.Scheduling capability: no IActorReminders is registered.");

        return reminders.CancelAsync(reminder, Stopping);
    }

    public ValueTask ReplyAsync<TResponse>(TResponse response, CancellationToken ct = default) {
        if (correlationId != Guid.Empty) {
            _recordedResponse = response;
            _recordedFault    = null;
            _replied          = true;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ReplyFaultAsync(Exception error, CancellationToken ct = default) {
        if (correlationId != Guid.Empty) {
            _recordedFault    = error;
            _recordedResponse = null;
            _replied          = true;
        }

        return ValueTask.CompletedTask;
    }

    #endregion

    /// <summary>
    ///     Commits whatever <see cref="ReplyAsync{TResponse}" />/<see cref="ReplyFaultAsync" />
    ///     recorded during this turn - called by the turn dispatcher only once
    ///     <see cref="IActor.OnReceiveAsync" /> has returned without throwing. A turn that throws
    ///     never calls this: it faults the Ask with the original exception instead, regardless of
    ///     any reply recorded earlier in the same turn.
    /// </summary>
    internal void CommitReply() {
        if (correlationId == Guid.Empty) {
            return; // The turn was triggered by a Tell: no pending reply to commit.
        }

        if (!_replied) {
            owner.FaultPendingReply(correlationId,
                                    new InvalidOperationException($"Actor '{Self}' completed the turn without replying to correlation '{correlationId}'."));
            return;
        }

        if (_recordedFault is not null) {
            owner.FaultPendingReply(correlationId, _recordedFault);
        } else {
            owner.CompletePendingReply(correlationId, _recordedResponse);
        }
    }
}