#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Runtime;

internal static class ActorReminderSlot
{
    internal const string Prefix = "actor-reminder:";

    internal static string FormatKey(ActorReminder slot) =>
        Prefix + JsonSerializer.Serialize(new ActorReminderKey(slot.Target.Type, slot.Target.Key, slot.Name));

    internal static bool TryParseKey(string? key, out ActorReminder slot) {
        slot = default;
        if (key is null || !key.StartsWith(Prefix, StringComparison.Ordinal)) {
            return false;
        }

        try {
            var parsed = JsonSerializer.Deserialize<ActorReminderKey>(key[Prefix.Length..]);
            if (string.IsNullOrWhiteSpace(parsed.Type)
             || string.IsNullOrWhiteSpace(parsed.Key)
             || string.IsNullOrWhiteSpace(parsed.Name)) {
                return false;
            }

            slot = new ActorReminder(new ActorId(parsed.Type, parsed.Key), parsed.Name);
            return true;
        } catch (JsonException) {
            return false;
        }
    }
}

/// <summary>
///     Singleton reference-counted coordination table keyed strictly by structured
///     <see cref="ActorReminder" />. Stores no tenant or persisted row data and removes each entry
///     once its last holder or waiter leaves.
/// </summary>
public sealed class ActorReminderSlotLock
{
    private readonly object                               _gate  = new();
    private readonly Dictionary<ActorReminder, SlotEntry> _slots = new();

    /// <summary>Number of reminder slots currently held or awaited in the coordination table.</summary>
    public int ActiveSlotCount {
        get {
            lock (_gate) {
                return _slots.Count;
            }
        }
    }

    internal async ValueTask<IDisposable> AcquireAsync(ActorReminder slot, CancellationToken ct) {
        SlotEntry? entry;
        lock (_gate) {
            if (!_slots.TryGetValue(slot, out entry)) {
                entry = new SlotEntry();
                _slots.Add(slot, entry);
            }

            entry.RefCount++;
        }

        try {
            await entry.Semaphore.WaitAsync(ct);
        } catch {
            ReleaseReference(slot, entry);
            throw;
        }

        return new Lease(this, slot, entry);
    }

    private void Release(ActorReminder slot, SlotEntry entry) {
        entry.Semaphore.Release();
        ReleaseReference(slot, entry);
    }

    private void ReleaseReference(ActorReminder slot, SlotEntry entry) {
        var dispose = false;
        lock (_gate) {
            entry.RefCount--;
            if (entry.RefCount == 0) {
                _slots.Remove(slot);
                dispose = true;
            }
        }

        if (dispose) {
            entry.Semaphore.Dispose();
        }
    }

    private sealed class SlotEntry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int           RefCount;
    }

    private sealed class Lease(ActorReminderSlotLock owner, ActorReminder slot, SlotEntry entry) : IDisposable
    {
        private int _released;

        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) {
                owner.Release(slot, entry);
            }
        }
    }
}

/// <summary>
///     Scoped reminder delivery guard querying persistent job registrations in the current tenant
///     scope while coordinating same-slot transitions through <see cref="ActorReminderSlotLock" />.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
public sealed class ActorReminderDeliveryGuard<TJob>(
    IRepository<TJob>     jobs,
    ActorReminderSlotLock slotLock,
    IScheduledJobRegistry registry
) : IActorReminderDeliveryGuard
    where TJob : SchemataJob
{
    /// <inheritdoc />
    public async ValueTask<ActorReminderAdmission> TryAdmitAsync(
        ActorReminderFire fire,
        Func<bool>        tryEnqueue,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(tryEnqueue);
        if (string.IsNullOrWhiteSpace(fire.Job) || fire.Version == Guid.Empty) {
            return ActorReminderAdmission.Stale;
        }

        using var _ = await slotLock.AcquireAsync(fire.Slot, ct);
        if (!await IsCurrentAsync(fire, allowCompleted: false, ct)) {
            return ActorReminderAdmission.Stale;
        }

        return tryEnqueue()
            ? ActorReminderAdmission.Enqueued
            : ActorReminderAdmission.RetryWait;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ShouldDeliverTurnAsync(
        ActorReminderFire fire,
        CancellationToken ct = default
    ) {
        if (string.IsNullOrWhiteSpace(fire.Job) || fire.Version == Guid.Empty) {
            return false;
        }

        using var _ = await slotLock.AcquireAsync(fire.Slot, ct);
        return await IsCurrentAsync(fire, allowCompleted: true, ct);
    }

    private async ValueTask<bool> IsCurrentAsync(ActorReminderFire fire, bool allowCompleted, CancellationToken ct) {
        if (registry.ResolveKey(typeof(ActorReminderJob<TJob>)) is not { } jobKey) return false;

        var key = ActorReminderSlot.FormatKey(fire.Slot);
        var persistedKey = await jobs.FirstOrDefaultAsync(
            query => query.Where(job => job.CanonicalName == fire.Job
                                     && job.Key == key
                                     && (job.State == JobState.Active || (allowCompleted && job.State == JobState.Completed))
                                     && job.ScheduleVersion == fire.Version)
                          .Select(job => job.JobKey),
            ct,
            new(IgnoreCache: true));
        return string.Equals(persistedKey, jobKey, StringComparison.Ordinal);
    }
}
