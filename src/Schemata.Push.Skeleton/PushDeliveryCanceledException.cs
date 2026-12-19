#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading;

namespace Schemata.Push.Skeleton;

/// <summary>Caller cancellation of a push dispatch that may already have observed some outcomes.</summary>
/// <param name="results">The transport or endpoint outcomes known when work stopped.</param>
/// <param name="cancellationToken">The token that cancelled the dispatch.</param>
/// <param name="cause">The original cancellation, when available.</param>
public sealed class PushDeliveryCanceledException(ImmutableArray<TransportResult> results, CancellationToken cancellationToken,
    OperationCanceledException? cause = null)
    : OperationCanceledException("Push delivery was cancelled.", cause, cancellationToken)
{
    /// <summary>Gets the known outcomes; targets not listed have no recorded outcome.</summary>
    public ImmutableArray<TransportResult> Results { get; } = results;
}
