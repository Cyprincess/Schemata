using System;
using System.Threading;

namespace Schemata.Push.Skeleton;

/// <summary>
///     In-process cancellation exception carrying the partial <see cref="PushReport" /> of
///     endpoints whose outcomes were already observed before caller cancellation stopped the loop.
/// </summary>
public sealed class PushExecutionCanceledException(
    PushReport                  partialReport,
    CancellationToken           cancellationToken,
    OperationCanceledException? cause = null
) : OperationCanceledException(
    cause?.Message ?? "Push execution was canceled.",
    cause,
    cancellationToken)
{
    /// <summary>The observed outcomes recorded prior to cancellation.</summary>
    public PushReport PartialReport { get; } = partialReport;
}
