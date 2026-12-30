using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;

namespace Schemata.Event.Skeleton;

/// <summary>Handles events of type <typeparamref name="TEvent" />.</summary>
public interface IEventHandler<in TEvent>
    where TEvent : IEvent
{
    /// <summary>Processes the event with this consumption's match projection and execution scope.</summary>
    Task HandleAsync(TEvent @event, IReadOnlyList<EventSubscriptionMatch> matches,
        AdviceContext advice, CancellationToken ct = default);
}
