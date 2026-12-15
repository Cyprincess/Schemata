using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     Provider seam for durable external-effect intent and completion records, consumed by the flow
///     engines around every <see cref="Schemata.Flow.Skeleton.Models.ProcedureTaskBase" /> body invocation.
///     Install one recorder through dependency injection; with no recorder installed the engines still
///     generate and forward <see cref="FlowTaskContext.RequestId" /> but keep no records.
/// </summary>
/// <remarks>
///     <para>
///         Implementations commit intent records and state transitions in short transactions decoupled from
///         the outer flow transition <see cref="IUnitOfWork" />, so recorded, completed, and outcome-unknown
///         intents survive outer rollbacks.
///     </para>
///     <para>
///         The engine derives each <see cref="FlowEffectIntent.RequestId" /> solely from the token's
///         persisted <c>Bookkeeping</c> sequence counter, so a rolled-back transition reproduces the same
///         request identifiers on retry. Existing <see cref="FlowEffectState.Completed" /> records skip
///         re-execution, while <see cref="FlowEffectState.OutcomeUnknown" /> or pre-existing
///         <see cref="FlowEffectState.Recorded" /> records surface
///         <see cref="FlowEffectOutcomeUnknownException" /> immediately.
///     </para>
/// </remarks>
public interface IFlowEffectRecorder
{
    /// <summary>
    ///     Counts the <see cref="FlowEffectState.Completed" /> intent records persisted for
    ///     <paramref name="token" />.
    /// </summary>
    /// <param name="token">Canonical name of the token performing the effect.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<long> CountIntentsAsync(string token, CancellationToken ct);

    /// <summary>
    ///     Durably records <paramref name="intent" /> independently of the outer transition unit of work
    ///     and returns the authoritative record for <see cref="FlowEffectIntent.RequestId" />: the stored
    ///     record with <see cref="FlowEffectIntent.IsExisting" /> set to <see langword="true" /> when one
    ///     already exists, otherwise the newly recorded intent.
    /// </summary>
    /// <param name="intent">The intent to record.</param>
    /// <param name="unitOfWork">The outer unit of work for the current transition.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<FlowEffectIntent> RecordIntentAsync(FlowEffectIntent intent, IUnitOfWork unitOfWork, CancellationToken ct);

    /// <summary>
    ///     Durably settles the intent identified by <paramref name="requestId" /> as
    ///     <see cref="FlowEffectState.Completed" /> after the task body returned normally.
    /// </summary>
    /// <param name="requestId">The request identifier the intent was recorded with.</param>
    /// <param name="unitOfWork">The outer unit of work for the current transition.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask RecordCompletionAsync(string requestId, IUnitOfWork unitOfWork, CancellationToken ct);

    /// <summary>
    ///     Durably settles the intent identified by <paramref name="requestId" /> as
    ///     <see cref="FlowEffectState.OutcomeUnknown" /> after the task handler reported an indeterminate
    ///     external outcome, preserving the record across outer transaction rollbacks so retries block
    ///     duplicate execution.
    /// </summary>
    /// <param name="requestId">The request identifier the intent was recorded with.</param>
    /// <param name="unitOfWork">The outer unit of work for the current transition.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask RecordOutcomeUnknownAsync(string requestId, IUnitOfWork unitOfWork, CancellationToken ct);
}
