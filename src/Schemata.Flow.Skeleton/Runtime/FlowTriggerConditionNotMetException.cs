using System.Collections.Generic;
using Schemata.Abstractions.Exceptions;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>A live catch matched the trigger, but its transition conditions did not accept the payload.</summary>
public sealed class FlowTriggerConditionNotMetException(string trigger, string? state)
    : InvalidArgumentException(FlowResources.STATE_MACHINE_INVALID_TRIGGER,
        new Dictionary<string, string?> { ["trigger"] = trigger, ["state"] = state })
{
    internal string Trigger { get; } = trigger;

    internal string? State { get; } = state;
}
