namespace Schemata.Event.Skeleton;

/// <summary>Read-only projection of a matched dynamic event subscription.</summary>
/// <param name="SubscriptionId">Stable subscription identifier.</param>
/// <param name="Kind">The dynamic subscription kind owned by a matching handler.</param>
/// <param name="EventType">Wire-format event name matched by this subscription.</param>
/// <param name="Target">Target resource canonical name consumed by the dynamic handler.</param>
/// <param name="Token">Optional token canonical name for addressed message delivery.</param>
/// <param name="Element">Optional workflow or target element identifier.</param>
public sealed record EventSubscriptionMatch(
    string  SubscriptionId,
    string  Kind,
    string  EventType,
    string  Target,
    string? Token,
    string? Element
);
