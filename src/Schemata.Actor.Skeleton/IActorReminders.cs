using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;

namespace Schemata.Actor.Skeleton;

/// <summary>
///     Durable, delayed delivery of a message to an actor, surviving process restarts. Declared
///     here so a consumer can depend on the capability without depending on whichever bridge
///     package implements it.
/// </summary>
/// <remarks>
///     <see cref="IActorContext.ScheduleAsync" /> is implemented in terms of this interface: it
///     resolves <see cref="IActorReminders" /> from the current turn's scope and forwards to
///     <see cref="ScheduleAsync" />, or throws a clear exception when no implementation is
///     registered — it never becomes a silent no-op.
/// </remarks>
public interface IActorReminders
{
    /// <summary>
    ///     Schedules <paramref name="payload" /> for durable delivery to <paramref name="target" />
    ///     after <paramref name="delay" />, optionally repeating every <paramref name="period" />.
    /// </summary>
    /// <param name="target">The actor to deliver the reminder to.</param>
    /// <param name="payload">The registered reminder message to deliver when the reminder fires.</param>
    /// <param name="delay">The non-negative delay before the first delivery.</param>
    /// <param name="reminderName">
    ///     The name identifying this reminder, unique within <paramref name="target" />, used to
    ///     cancel it later with <see cref="CancelAsync" />.
    /// </param>
    /// <param name="period">Optional positive interval for recurring deliveries.</param>
    /// <param name="ct">A cancellation token.</param>
    Task<ActorReminder> ScheduleAsync(
        ActorId target, IMessage payload, TimeSpan delay, string reminderName,
        TimeSpan? period = null, CancellationToken ct = default);

    /// <summary>Suppresses pending deliveries; an already executing delivery is allowed to finish.</summary>
    /// <param name="reminder">The tenant/actor-bound reminder slot.</param>
    /// <param name="ct">A cancellation token.</param>
    Task CancelAsync(ActorReminder reminder, CancellationToken ct = default);
}
