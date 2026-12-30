using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton;

/// <summary>
///     Entity-agnostic scheduler surface: lifecycle, schedule pausing, and one-shot triggering.
///     Job-typed schedule operations are exposed by <see cref="IScheduler{TJob,TExecution}" />.
/// </summary>
public interface IScheduler
{
    /// <summary>Enables job dispatch.  Called by the host bootstrap.</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>Cancels every active timer and clears the in-memory registry.</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>Pauses the active or completed schedule for <paramref name="job" /> and cancels its associated pending occurrences.</summary>
    /// <remarks>Running executions, independent manual fires, and historical outcomes are preserved.</remarks>
    Task UnscheduleAsync(string job, CancellationToken ct);

    /// <summary>Pauses the schedule and cancels its associated pending occurrences in the supplied execution context.</summary>
    /// <remarks>A supplied <paramref name="expected" /> must match the job at the write boundary.</remarks>
    Task UnscheduleAsync(string job, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null);

    /// <summary>
    ///     Persists an independent one-shot execution of <typeparamref name="TJobType" />.
    ///     Each fire has its own operation name, even when several fires refer to the same job.
    ///     A future <see cref="JobContext.StartTime" /> gives that execution its own timer.
    /// </summary>
    /// <remarks>
    ///     The Pending row is committed in its own unit of work resolved from the
    ///     framework service provider. Callers cannot join the commit to an outer
    ///     business transaction: if the outer transaction rolls back, the orphaned
    ///     Pending row is still drained by the dispatcher (and typically fails with
    ///     a missing handler when the business context that produced it never landed).
    ///     The contract provides eventual consistency.
    ///     <para>
    ///         The trigger enters the base command lifecycle directly. Scheduler-initiated fires
    ///         carry no caller identity; the user-facing <c>:run</c> method admits its caller at the
    ///         resource envelope before reaching the same lifecycle.
    ///     </para>
    /// </remarks>
    Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct)
        where TJobType : class, IScheduledJob;

    /// <summary>One-shot invocation of <typeparamref name="TJobType" /> on the current execution side.</summary>
    Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct)
        where TJobType : class, IScheduledJob;
}

/// <summary>
///     In-memory scheduler that fires <see cref="IScheduledJob" /> instances
///     according to their <see cref="IScheduleDefinition" />. Lifecycle observers receive notifications for persisted schedules and executions.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public interface IScheduler<TJob, TExecution> : IScheduler
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    /// <summary>
    ///     Registers <paramref name="job" /> in the in-memory registry and arms
    ///     its timer.  Subsequent calls under the same name replace the entry.
    /// </summary>
    Task ScheduleAsync(TJob job, CancellationToken ct);

    /// <summary>
    ///     Registers <paramref name="job" /> with string variables mirrored to <see cref="SchemataJob.Variables" />.
    /// </summary>
    Task ScheduleAsync(TJob job, IReadOnlyDictionary<string, string?>? variables, CancellationToken ct);

    /// <summary>
    ///     Registers <paramref name="job" /> on the current execution side without selecting a public transport again.
    /// </summary>
    /// <remarks>
    ///     A supplied <paramref name="expected" /> must match the slot at the write boundary.
    ///     Replacing an occupied slot this way starts a new schedule generation even when its inputs match.
    /// </remarks>
    Task ScheduleAsync(TJob job, IReadOnlyDictionary<string, string?>? variables, AdviceContext parent, CancellationToken ct,
                       ScheduleRevision? expected = null);

    /// <summary>Submits a one-shot fire by its registered <see cref="JobContext.JobKey" /> on the current execution side.</summary>
    /// <returns>The persisted execution for the submitted fire.</returns>
    Task<TExecution> TriggerAsync(JobContext context, AdviceContext parent, CancellationToken ct);

    /// <summary>Reschedules a persisted <paramref name="job" /> on host startup.</summary>
    Task RescheduleAsync(TJob job, CancellationToken ct);
}
