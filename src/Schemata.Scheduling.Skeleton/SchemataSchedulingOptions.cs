using System;
using System.Collections.Generic;

namespace Schemata.Scheduling.Skeleton;

/// <summary>
///     Options controlling how the scheduler reacts to missed fires and which jobs it tracks.
/// </summary>
public class SchemataSchedulingOptions
{
    /// <summary>
    ///     Registered jobs. Entries with a <see cref="JobRegistration.Schedule" /> are materialized
    ///     and armed on startup; entries with a <see langword="null" /> schedule are keyed only, so a
    ///     job triggered on-demand via <c>IScheduler.TriggerAsync</c> resolves its stable key after a
    ///     restart.
    /// </summary>
    public List<JobRegistration> Jobs { get; } = [];

    /// <summary>
    ///     Policy applied when a job's <c>NextRunTime</c> is in the past at the
    ///     moment the scheduler observes it (typically right after a restart or
    ///     a paused->active transition).  Defaults to
    ///     <see cref="MissedFirePolicy.FireOnce" />.
    /// </summary>
    public MissedFirePolicy MissedFirePolicy { get; set; } = MissedFirePolicy.FireOnce;

    /// <summary>Maximum number of missed occurrences replayed by <see cref="MissedFirePolicy.FireAll" />.</summary>
    public int MaxMissedWalk { get; set; } = 100_000;

    /// <summary>Interval between persisted operation state reads while waiting in-process.</summary>
    public TimeSpan OperationPollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    ///     Default renewable ownership lease for scheduled claims and inline operations.
    ///     A job registration overrides scheduled execution duration with <see cref="JobRegistration.Lease" />.
    ///     Defaults to 5 minutes.
    /// </summary>
    public TimeSpan ExecutionLease { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Maximum number of durable executions processed concurrently in a dispatch pass.</summary>
    public int MaxConcurrentExecutions { get; set; } = 4;

    /// <summary>Number of attempts made to load and arm durable schedules during startup.</summary>
    public int StartupRetryAttempts { get; set; } = 4;

    /// <summary>Maximum fractional variation of retry delays, between zero and one.</summary>
    public double RetryJitterFactor { get; set; } = 0.2;
}
