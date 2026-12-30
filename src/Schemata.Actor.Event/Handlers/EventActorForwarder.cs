using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Actor.Skeleton;
using Schemata.Event.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Event.Handlers;

/// <summary>
///     Delivers every event of type <typeparamref name="TEvent" /> to the actors resolved by every
///     registered <see cref="IEventActorRoute{TEvent}" />, skipping routes that resolve
///     <see langword="null" />. The event instance itself is the mailbox payload -
///     <see cref="IEvent" /> already is <see cref="IMessage" /> - so no wrapper type is introduced.
///     With no route registered for <typeparamref name="TEvent" /> this type is never resolved and
///     nothing is delivered.
/// </summary>
public sealed class EventActorForwarder<TEvent>(
    IEnumerable<IEventActorRoute<TEvent>> routes,
    IActorSystem                          actors
) : IEventHandler<TEvent>
    where TEvent : IEvent
{
    #region IEventHandler<TEvent> Members

    public async Task HandleAsync(TEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice,
        CancellationToken ct = default) {
        var services = advice.ServiceProvider;
        var context = MessageContexts.Capture(services);

        foreach (var route in routes) {
            if (route.Resolve(@event) is not { } target) {
                continue;
            }

            var actor = await actors.GetAsync(target);
            await actor.TellAsync(services, @event, context, ct);
        }
    }

    #endregion
}
