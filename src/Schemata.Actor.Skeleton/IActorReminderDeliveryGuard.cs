#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Actor.Skeleton;

/// <summary>Outcome of a locked reminder mailbox-admission attempt.</summary>
public enum ActorReminderAdmission
{
    /// <summary>The firing is no longer current and must be dropped without enqueuing.</summary>
    Stale,

    /// <summary>The firing is still current, but mailbox capacity was unavailable; wait and retry.</summary>
    RetryWait,

    /// <summary>The firing was verified current and synchronously enqueued into the mailbox.</summary>
    Enqueued,
}

/// <summary>
///     Coordinates reminder scheduling/cancellation with bounded-mailbox admission and turn entry
///     for the same <see cref="ActorReminder" /> slot.
/// </summary>
public interface IActorReminderDeliveryGuard
{
    /// <summary>
    ///     Acquires the per-slot coordination lock, verifies the persisted reminder registration is
    ///     still active in the firing's generation without cache, and invokes
    ///     <paramref name="tryEnqueue" /> synchronously while holding the lock.
    /// </summary>
    ValueTask<ActorReminderAdmission> TryAdmitAsync(
        ActorReminderFire fire,
        Func<bool>        tryEnqueue,
        CancellationToken ct = default);

    /// <summary>
    ///     Acquires the per-slot coordination lock in the turn's own service scope, verifies the
    ///     persisted reminder registration is still active or completed in the firing's generation
    ///     without cache, and releases the lock before returning.
    /// </summary>
    ValueTask<bool> ShouldDeliverTurnAsync(
        ActorReminderFire fire,
        CancellationToken ct = default);
}
