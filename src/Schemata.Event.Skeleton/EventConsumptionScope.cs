using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Identifies one consumption scope (the local in-process scope or a broker queue) and the
///     dynamic subscription kinds it opts into matching.
/// </summary>
/// <param name="Name">The fixed local scope name or broker queue name.</param>
/// <param name="SubscriptionKinds">The ordinal set of dynamic subscription kinds enabled for this scope.</param>
public sealed record EventConsumptionScope(string Name, IReadOnlySet<string> SubscriptionKinds)
{
    /// <summary>Fixed scope name used by the in-process event consumer.</summary>
    public const string LocalName = "in-process";

    /// <summary>Default local scope with no dynamic subscription kinds enabled.</summary>
    public static EventConsumptionScope LocalDefault { get; } =
        new(LocalName, FrozenSet<string>.Empty);
}
