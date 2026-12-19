#nullable enable
using System.Collections.Immutable;
using Schemata.Abstractions.Resource;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Scheduling;

/// <summary>The result of submitting a deferred push dispatch.</summary>
/// <param name="Operation">The durable scheduling acknowledgement, if a scheduler was available.</param>
/// <param name="Results">The actual transport outcomes when the push ran immediately.</param>
public sealed record PushSubmissionResult(Operation? Operation, ImmutableArray<TransportResult> Results);
