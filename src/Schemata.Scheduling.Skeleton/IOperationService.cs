using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;

namespace Schemata.Scheduling.Skeleton;

/// <summary>
///     Provides in-process access to scheduler-backed long-running operations.
/// </summary>
public interface IOperationService
{
    /// <summary>Gets the current snapshot of an operation without waiting for completion.</summary>
    /// <param name="operation">The canonical or leaf operation name.</param>
    /// <param name="ct">Cancellation token for the read.</param>
    /// <returns>The current operation snapshot.</returns>
    ValueTask<Operation> GetAsync(string operation, CancellationToken ct = default);

    /// <summary>Observes execution snapshots until the operation reaches a terminal state.</summary>
    /// <param name="operation">The canonical or leaf operation name.</param>
    /// <param name="ct">Cancellation token controlling the wait duration.</param>
    /// <returns>The terminal operation snapshot.</returns>
    ValueTask<Operation> WaitAsync(string operation, CancellationToken ct = default);

    /// <summary>Observes an operation to completion in the caller's execution scope.</summary>
    ValueTask<Operation> WaitAsync(string operation, AdviceContext parent, CancellationToken ct);

    /// <summary>Commits cancellation of one pending or running operation without unscheduling the job.</summary>
    /// <remarks>
    ///     A confirmed cancellation signals the matching local execution before timer updates.
    ///     Token callbacks run synchronously; <see cref="CancellationTokenSource" /> aggregates their failures into an
    ///     <see cref="AggregateException" />. Failures raised while disposing the scopes used by the
    ///     cancellation may be aggregated with it as well.
    /// </remarks>
    /// <param name="operation">The canonical or leaf operation name.</param>
    /// <param name="ct">Cancellation token for the cancellation request.</param>
    /// <returns>The terminal cancelled operation snapshot.</returns>
    ValueTask<Operation> CancelAsync(string operation, CancellationToken ct = default);

    /// <summary>Cancels a pending or running operation using the current execution context.</summary>
    /// <param name="operation">The canonical or leaf operation name.</param>
    /// <param name="parent">The calling advice context on the execution side.</param>
    /// <param name="ct">Cancellation token for the cancellation request.</param>
    /// <returns>The terminal cancelled operation snapshot.</returns>
    ValueTask<Operation> CancelAsync(string operation, AdviceContext parent, CancellationToken ct = default);

    /// <summary>Runs inline work after persisting its operation identity, then records the terminal outcome.</summary>
    /// <param name="method">The custom method executing the operation.</param>
    /// <param name="execute">Inline work receiving the persisted operation and returning serialized output.</param>
    /// <param name="ct">Cancellation token controlling the work.</param>
    /// <returns>The persisted terminal operation.</returns>
    ValueTask<Operation> ExecuteAsync(
        string method,
        Func<Operation, CancellationToken, ValueTask<string?>> execute,
        CancellationToken ct = default
    );
}
