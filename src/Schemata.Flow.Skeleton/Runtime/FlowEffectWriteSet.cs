#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     Tracks effect request identifiers whose outcome was reported unknown during a single Flow
///     persistence invocation so they can be settled after the outer unit of work is disposed.
///     Holds only identifiers in occurrence order, with no delegates, contexts, or units of work.
/// </summary>
public sealed class FlowEffectWriteSet
{
    private readonly List<string> _unknownOutcomes = [];

    /// <summary>Effect request identifiers reported unknown during this invocation, in occurrence order.</summary>
    public IReadOnlyList<string> UnknownOutcomes => _unknownOutcomes;

    /// <summary>Records an effect request identifier whose outcome was reported unknown.</summary>
    public void RecordOutcomeUnknown(string requestId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (!_unknownOutcomes.Contains(requestId, StringComparer.Ordinal)) {
            _unknownOutcomes.Add(requestId);
        }
    }
}
