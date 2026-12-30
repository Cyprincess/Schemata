#nullable enable

using System;

namespace Schemata.Actor.Skeleton;

/// <summary>
///     Value metadata identifying a single scheduled reminder firing for mailbox admission and
///     turn-entry validation. Carries only value fields with no captured scope or delegate.
/// </summary>
/// <param name="Slot">The structured actor and reminder-name slot.</param>
/// <param name="Job">Canonical name of the persisted reminder job row.</param>
/// <param name="Version">Schedule generation captured for this firing.</param>
public readonly record struct ActorReminderFire(ActorReminder Slot, string Job, Guid Version);
