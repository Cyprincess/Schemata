using System;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Immutable optimistic-snapshot reference captured from an originating business entity at publish time.
/// </summary>
/// <param name="CanonicalName">The source entity's canonical resource name.</param>
/// <param name="Timestamp">The source entity's concurrency stamp when the event was published.</param>
public sealed record EventSourceSnapshot(string? CanonicalName, Guid Timestamp);
