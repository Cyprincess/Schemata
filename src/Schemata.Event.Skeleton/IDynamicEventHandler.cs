namespace Schemata.Event.Skeleton;

/// <summary>
///     Marks an <see cref="IEventHandler{TEvent}" /> as dynamically activated only when the current
///     consumption scope yields at least one <see cref="EventSubscriptionMatch" /> matching
///     <see cref="SubscriptionKind" />.
/// </summary>
public interface IDynamicEventHandler
{
    /// <summary>The ordinal subscription kind that activates this handler.</summary>
    string SubscriptionKind { get; }
}
