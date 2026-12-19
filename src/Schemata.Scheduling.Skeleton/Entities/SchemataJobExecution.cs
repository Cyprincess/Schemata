using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

namespace Schemata.Scheduling.Skeleton.Entities;

/// <summary>
///     Durable execution row for a scheduled occurrence or an explicit run.
///     The execution store persists claims, leases, and results. Scheduling settles the execution
///     and, when it owns a scheduled occurrence, records the job's next state and schedule.
///     A staged result in <see cref="SettlementState" /> remains separate from the execution's
///     <see cref="State" /> until settlement commits. <see cref="OperationMapper" /> projects
///     the execution into the public <see cref="Operation" /> envelope.
/// </summary>
[Table("SchemataJobExecutions")]
[CanonicalName("operations/{operation}")]
[PrimaryKey(nameof(Uid))]
public class SchemataJobExecution : IIdentifier, ICanonicalName, IConcurrency, ISoftDelete, ITimestamp
{
    [JsonIgnore]
    public virtual Dictionary<string, string?>? MessageContext { get; set; }

    /// <summary>
    ///     AIP-122 canonical name of the originating <see cref="SchemataJob" />, or
    ///     <see langword="null" /> when this execution does not correspond to a persistent
    ///     scheduler entry (e.g. one-shot triggers raised by <see cref="IScheduler.TriggerAsync{TJob}" />
    ///     for back-channel logout, push dispatch, or resource purge).
    /// </summary>
    [ResourceReference(typeof(SchemataJob))]
    public virtual string? Job { get; set; }

    [ResourceReference]
    public virtual string? Subject { get; set; }

    public virtual Guid ScheduleVersion { get; set; }

    /// <summary>
    ///     Original due time of a schedule-owned occurrence, retained through body retry backoff.
    ///     A manually triggered execution has no occurrence, even when associated with a job.
    /// </summary>
    [JsonIgnore]
    public virtual DateTime? OccurrenceTime { get; set; }

    /// <summary>
    ///     The custom method verb that dispatched this execution as a long-running
    ///     operation (e.g. <c>purge</c>); <c>null</c> for ordinary cron / periodic fires.
    /// </summary>
    public virtual string? Method { get; set; }

    /// <summary>Stable job key resolving cron, periodic, one-time, and durable operation fires after a restart.</summary>
    public virtual string? JobKey { get; set; }

    /// <summary>Serialized typed arguments replayed by cron, periodic, one-time, and durable operation fires.</summary>
    public virtual string? ArgsJson { get; set; }

    /// <summary>
    ///     Free-form string variables carried to the dispatched job through
    ///     <see cref="JobContext.Variables" />. Copied from the trigger context (one-shot fires)
    ///     or the <see cref="SchemataJob.Variables" /> row (durable fires) when the Pending row is
    ///     materialized, so the dispatch path replays them after a restart. Provider-managed JSON column.
    /// </summary>
    public virtual Dictionary<string, string?>? Variables { get; set; }

    /// <summary>Lifecycle state of this execution.</summary>
    public virtual ExecutionState State { get; set; }

    /// <summary>Wall-clock start time recorded by the scheduler at trigger.</summary>
    public virtual DateTime StartTime { get; set; }

    /// <summary>Wall-clock end time, set when the execution finishes.</summary>
    public virtual DateTime? EndTime { get; set; }

    /// <summary>Diagnostic message captured on failure.</summary>
    public virtual string? RecentError { get; set; }

    /// <summary>
    ///     Serialized result document. A scheduled job can assign it through
    ///     <see cref="JobContext.Execution" />; an inline operation supplies it as its callback result.
    ///     Settlement persists the output, and the operation envelope exposes it for successful executions.
    /// </summary>
    public virtual string? Output { get; set; }

    /// <summary>
    ///     Number of times this execution has been claimed for body execution. The store increments it atomically
    ///     with every body claim, including crash-recovery reclaims, so the retry ceiling configured on
    ///     the job registration keeps counting across attempts. Settlement-only reclaim retains the count.
    /// </summary>
    public virtual int Attempt { get; set; }

    /// <summary>
    ///     Instant at which execution ownership lapses. Scheduled jobs renew from claim through
    ///     setup and termination and may be reclaimed after expiry. Inline operations renew the
    ///     same lease and fail after expiry because their callbacks cannot be replayed.
    /// </summary>
    public virtual DateTime? LeaseExpireTime { get; set; }

    /// <summary>The staged terminal state used to resume settlement without rerunning the job body.</summary>
    public virtual ExecutionState? SettlementState { get; set; }

    public virtual DateTime? SettlementEndTime { get; set; }

    public virtual string? SettlementError { get; set; }

    public virtual JobState? SettlementJobState { get; set; }

    /// <summary>Job state before projecting the settlement, or null when it did not own the occurrence.</summary>
    public virtual JobState? SettlementOriginalJobState { get; set; }

    public virtual DateTime? SettlementOriginalRecentRunTime { get; set; }

    public virtual DateTime? SettlementOriginalNextRunTime { get; set; }

    public virtual DateTime? SettlementRecentRunTime { get; set; }

    public virtual string? SettlementRecentError { get; set; }

    public virtual DateTime? SettlementNextRunTime { get; set; }

    #region ICanonicalName Members

    public virtual string? Name { get; set; }

    public virtual string? CanonicalName { get; set; }

    #endregion

    #region IConcurrency Members

    [ConcurrencyCheck]
    public virtual Guid Timestamp { get; set; }

    #endregion

    #region IIdentifier Members
    public virtual Guid Uid { get; set; }

    #endregion

    #region ISoftDelete Members

    public virtual DateTime? DeleteTime { get; set; }

    public virtual DateTime? PurgeTime { get; set; }

    #endregion

    #region ITimestamp Members

    public virtual DateTime? CreateTime { get; set; }

    public virtual DateTime? UpdateTime { get; set; }

    #endregion
}
