# Events

The event bus publishes typed notifications to local static handlers, dynamically matched consumers, or RabbitMQ consumer groups. Hosts choose a producer and configure dynamic matching independently for each consumer scope. Use [Dispatch](../dispatch/overview.md) for one request and one response.

## Where the code lives

- `src/Schemata.Event.Skeleton/`: `IEvent`, `IEventBus`, `EventContext`, `EventConsumption`, `EventConsumptionScope`, `EventSubscriptionMatch`, `EventSourceSnapshot`, `IEventHandler<TEvent>`, `IDynamicEventHandler`, `IEventSubscriptionSource`, `IEventLifecycleObserver`, and publish/consume advisors.
- `src/Schemata.Event.Foundation/`: `SchemataEventFeature`, `EventBuilder`, `EventProducerBuilder`, `EventConsumerBuilder`, `EventBus`, `EventConsumer`, `InProcessEventTransport`, `EventPublishException`, `DefaultEventTypeRegistry`, and optional repository-backed matching (`SchemataEventSubscription`, `RepositoryEventSubscriptionSource`, `UseRepositorySubscriptions()`).
- `src/Schemata.Event.RabbitMq/`: `RabbitMqEventTransport`, `RabbitMqConsumerHost`, `RabbitMqEventOptions`, and `EventCorrelationHeaders`.

## Startup and optional capabilities

`schema.UseEvent()` installs Dispatch message scopes, `IEventTypeRegistry`, and stateless `EventConsumer`. Select a producer transport separately.

- **Local static delivery:** call `.UseProducer(p => p.UseInProcess())` and `.UseHandler<TEvent, THandler>()`. Static-only scopes dispatch directly by the event's runtime type without requiring stable wire names, JSON serialization, `IEventSubscriptionSource`, or repositories.
- **Dynamic subscription matching:** install a subscription source (`.UseRepositorySubscriptions()` from Foundation or an application implementation) and explicitly opt each consumer scope into the subscription kinds it handles with `.UseConsumer(c => c.UseInProcess().MatchDynamic(kind))` or RabbitMQ `.MatchDynamic(kind)`. Static-only scopes in the same host never resolve the subscription source or repository.
- **Cross-process delivery:** add `Schemata.Event.RabbitMq` and configure `.UseProducer(p => p.UseRabbitMq(...))` and/or `.UseConsumer(c => c.UseRabbitMq(...))`. See [providers](providers.md).

## Stable wire names

`RegisterEvent<TEvent>(name)` registers a one-to-one ordinal mapping between a closed, instantiable `IEvent` type and a stable wire name. The registry rejects empty names, duplicate names assigned to different types, and conflicting names for an already-registered type; repeating the exact same pair is allowed.

- **Local static-only hosts** do not require `RegisterEvent`. `IEventTypeRegistry.GetName(Type)` returns `null` for unregistered types.
- **RabbitMQ and dynamic matching** require a registered stable name via `RequireName(Type)` and `Resolve(string)`. Neither publish nor consume substitutes a CLR type name for a missing wire name.

## Identity, correlation, source snapshots, and tracing

- **Event identity (`EventContext.EventId`):** `EventBus` generates one `Guid.NewGuid().ToString("N")` per publication. On RabbitMQ it travels in `BasicProperties.MessageId`. It connects publish, confirm, and consume observations and is never used as a resource `Name`.
- **Business correlation (`EventContext.Correlation`):** an optional ordinal `string`→`string` dictionary passed to `IEventBus.PublishAsync`. Dynamic subscription sources match `SchemataEventSubscription.CorrelationFilter` against these keys ordinally, and RabbitMQ carries them in `EventCorrelationHeaders`.
- **Request tracing and ambient scope (`MessageContext`):** `EventBus` captures `MessageContext` (such as tenancy and tracing metadata) from the caller's `IServiceProvider` via `MessageContexts.Capture` and restores it in the execution scope via `IMessageExecutionScopeRunner` (and across RabbitMQ via `MessageContextHeaders`). Ambient tracing stays separate from business correlation.
- **Source snapshot (`EventSourceSnapshot`):** source-aware `PublishAsync` overloads validate via `EventSourceContract` that the entity implements both `ICanonicalName` and `IConcurrency`, copying only `CanonicalName` and `Timestamp`. No live entity reference or CLR `SourceType` is retained, and the source entity is not serialized into the event payload.

## Extension points

- `IEventPublishAdvisor` and `IEventConsumeAdvisor` gate publication and consumption inside the restored message scope. Consumption passes one `AdviceContext` and the same match projection explicitly to the consume advisors and handlers.
- `IEventLifecycleObserver` observes `OnPublishedAsync`, `OnDeliveredAsync` (broker publisher confirms), and `OnConsumedAsync` (with `EventConsumption` status, group, and error).
- `IDynamicEventHandler` marks a handler (typically an `IEventHandler<IEvent>`) as eligible only when its `SubscriptionKind` appears in the current match projection.
- `ConfigureRouting<TEvent>(EventRouting.CompetingConsumers)` selects only the first eligible handler in the current consumption scope instead of the default `EventRouting.Broadcast`. It does not alter RabbitMQ queue bindings or competing-consumer queue topology.

## Caveats

- Event operates independently of Scheduling and Push and never broadcasts through `IRequestDispatcher`.
- Neither in-process nor RabbitMQ publication makes a database commit and event delivery atomic. Use explicit response contracts or application-owned durability when delivery must survive crashes or retries.

## See also

- [Event bus guide](../../guides/event-bus.md)
- [Dispatch pipeline](dispatch-pipeline.md)
- [Providers](providers.md)
- [Publish after commit](../../cookbook/domain-events.md)
