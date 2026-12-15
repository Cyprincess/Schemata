# Event dispatch pipeline

The event pipeline runs producer and consumer work inside message execution scopes. The two providers share wire names and handler resolution, but they differ in where consume advice runs and when a call completes.

## Where the code lives

- `src/Schemata.Event.Foundation/Runtime/InProcessEventBus.cs` and `HandlerResolver.cs`: local publish and fan-out.
- `src/Schemata.Event.RabbitMq/Runtime/RabbitMqEventBus.cs` and `RabbitMqConsumerHost.cs`: broker publish and receipt.
- `src/Schemata.Event.Foundation/Observers/SchemataEventAuditObserver.cs` and `SchemataEventSubscriptionExtensions.cs`: recording and subscription matching.
- `src/Schemata.Entity.Event/Advisors/AdviceCommittedPendingEvents.cs`: commit-time publication of buffered events.

## Publish path

The bus captures message metadata from its invocation provider. A scoped runner restores that metadata in the selected execution scope; publish advice then sees an `AdviceContext` for that provider and an `EventContext` for the event. Both producers resolve the event's registered wire name, serialize it using the runtime type, and assign a correlation ID before advice.

`IEventPublishAdvisor` runs before publish observers. `Continue` proceeds, `Handle` returns without built-in dispatch, and `Block` fails the publish. `OnPublishedAsync` observers run in registration order before local handler lookup or broker send; a thrown observer prevents that action. After the broker confirms, the RabbitMQ producer runs `OnDeliveredAsync` hooks in ascending `Order`. A hook can fault the producer call after broker acceptance. The in-process path has no broker-delivery hook.

## Consume path

| Stage | In process | RabbitMQ |
| --- | --- | --- |
| Subscription lookup | Queries matching rows and, on normal handler dispatch, exposes the list even when empty. | A registered event with no matching row is acknowledged and dropped before deserialization. An unknown wire name is rejected. |
| Consume advisors | Run before handlers. `Handle` bypasses normal handler invocation and sets a successful outcome unless one is already present. `Block` records failure. | Run during finalization after the handler attempt. Returning `Handle` or `Block` cannot block a handler or change acknowledgement by itself. A thrown advisor fails delivery. |
| Handler invocation | If the normal path finds no handler candidates, publish returns without consume observers. | For matched rows, no handler is a delivery failure. Invalid or null payloads fail before normal finalization. |
| Consume observers | Execute in ascending `Order` after the outcome; observer failures are collected alongside the handler/advisor error and propagate to the publisher. | Execute in ascending `Order` after the handler attempt and consume advice. Finalization failures reach the consumer's acknowledgement path and can turn a handled event into a rejection. |

In-process dispatch awaits handlers and the scope's cleanup. RabbitMQ delivery owns its own scope; acknowledge or reject follows that scope's exit. A producer-confirmed message can still be rejected by a consumer.

## Subscriptions and routing

`SchemataEventSubscription` stores `EventType` and optional `CorrelationFilter` entries. Every filter key must exist in the event's metadata and its value must match ordinally; an empty filter matches without correlation metadata. The matched rows are available through scoped `IEventDispatchContext.MatchedSubscriptions`. The bus does not route a row to a handler by `Target` or `SubscriptionId`; consumers such as Flow interpret those values.

The resolver builds its candidates from the specific `IEventHandler<TEvent>` registrations, then appends `IEventHandler<IEvent>` catch-all registrations. An instance registered under both contracts is not added twice. `Broadcast` calls each candidate and awaits their tasks; `CompetingConsumers` calls the first candidate. These are local DI routing options and do not provision queues or target subscriptions.

## Audit row names

The default `SchemataEventAuditObserver` records a row as `Recorded` in `OnPublishedAsync` and commits it before delivery. The application must assign `SchemataEvent.Name` before canonical-name derivation, independently of the event wire name. See the [guide's naming advisor](../../guides/event-bus.md#prepare-audit-storage).

The consume callback uses the current record in process or looks it up by correlation ID on RabbitMQ. If it finds the row, it stores `Succeeded` and a serialized result or `Failed` and an error message. The default observer uses `Orders.Max`; register application observers with lower orders if their outcomes must precede audit. A message can remain `Recorded` when there is no consume observation, the worker cannot see the producer's audit store, or delivery fails before finalization. The audit observer does not mark broker confirmation as handler success.

## Delivery and transaction boundaries

A committed advisor prepares a callback after a mutation stages and enlists it for post-commit execution. `Schemata.Entity.Event` supplies a committed advisor for `IHasPendingEvents`. A failed database commit does not invoke the callback. Callback or broker failure after commit cannot undo the write. The default pending-event bridge drains the buffer and publishes sequentially; a failure stops that loop rather than retrying the remaining events. Use an application-owned durability mechanism when eventual delivery must survive a crash or retry.

## See also

- [Event overview](overview.md)
- [Provider registration and topology](providers.md)
- [Domain events recipe](../../cookbook/domain-events.md)
- [Pending entity events](../entity/pending-events.md)
