using System;

namespace Schemata.Scheduling.Skeleton;

/// <summary>The job identity and schedule generation expected by a conditional schedule write.</summary>
/// <param name="Uid">Identity of the observed job. An empty value with an empty version expects an unoccupied slot.</param>
/// <param name="Version">Schedule version of the observed job.</param>
public readonly record struct ScheduleRevision(Guid Uid, Guid Version);
