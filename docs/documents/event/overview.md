# Events

The event bus publishes typed notifications with stable wire names. Choose in-process fan-out when publishing should await local handlers, or the RabbitMQ provider when the producer and consumer run independently. Use [Messaging](../messaging/overview.md) for one request and one response.

## Where the code lives

- `src/Schemata.Event.Skeleton/`: `IEvent`, `IEventBus`, `EventContext`, `IEventHandler<TEvent>` and the audit/subscription entities.
- `src/Schemata.Event.Foundation/Builders/EventBuilder.cs` and `Features/SchemataEventFeature.cs`: registration.
- `src/Schemata.Event.Foundation/Runtime/DefaultEventTypeRegistry.cs` and `HandlerResolver.cs`: wire names and handler selection.
- `src/Schemata.Event.Foundation/Observers/SchemataEventAuditObserver.cs` and `SchemataEventSubscriptionExtensions.cs`: recording and subscription matching.

## Wire names

`RegisterEvent<TEvent>(name)` stages an explicit mapping for the event registry. The registry rejects empty names, a name assigned to two types, and a second name for an already registered type. Publish uses the event object's runtime type for name lookup and serialization, even when the caller supplies a base type as its generic argument. Publishing an unregistered runtime type fails. On RabbitMQ the name is the routing key; producers and consumers must agree on its payload contract.

## Startup

`schema.UseEvent()` installs the event registry, message scope services and the default audit observer. It returns an `EventBuilder`. Choose a producer to register `IEventBus` and the consumer services required by that provider. `UseHandler<TEvent,THandler>()` appends a scoped handler; it does not persist a subscription or create a broker binding. Configure JSON options and the [required repositories](providers.md) in the host.

## Event inputs and correlation

`IEventBus.PublishAsync` accepts an event, an optional source entity and optional string key/value correlation data. Source-aware overloads require an entity implementing both `ICanonicalName` and `IConcurrency`; the audit observer records its CLR type, canonical name and timestamp. The source entity is not embedded automatically in a RabbitMQ payload. Include any source identifier a remote handler needs in the event contract.

`EventContext` exposes the wire name, event payload, dispatch correlation ID, optional subscription correlation metadata, source, audit record and outcome. Subscription correlation metadata is distinct from the generated dispatch ID that ties a RabbitMQ delivery back to its producer's audit row.

## Extension points

Use `IEventPublishAdvisor` and `IEventConsumeAdvisor` for provider-specific dispatch stages, and `IEventLifecycleObserver` for publish or outcome side effects. `ConfigureRouting<TEvent>(EventRouting.CompetingConsumers)` chooses the first eligible local handler rather than broadcasting to all local candidates. The setting does not change broker topology or queue competing-consumer behavior. See the [dispatch pipeline](dispatch-pipeline.md) for ordering and the differences between providers.

## Caveats

The built-in audit records observability data, not queued work. Supply an audit resource name independent of the event wire name. Neither provider guarantees a business commit and a publish succeed together. If a caller needs to observe a response or needs durable retry, choose an explicit response or delivery mechanism instead of relying on event audit state.

## See also

- [Event bus guide](../../guides/event-bus.md)
- [Dispatch pipeline](dispatch-pipeline.md)
- [Providers](providers.md)
- [Publish after commit](../../cookbook/domain-events.md)
