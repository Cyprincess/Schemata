# Event providers

Choose an in-process transport for local handler execution within a publish call, or RabbitMQ for delivery across processes. Both providers share the same `EventBus` and `EventConsumer` pipeline, but the transport changes which operation reports completion and which failures the publisher observes.

## Where the code lives

- `src/Schemata.Event.Foundation/Builders/` and `Runtime/{EventBus,EventConsumer,InProcessEventTransport,EventPublishException}.cs`: unified publication, consumption, local transport, and publish outcome classification.
- `src/Schemata.Event.RabbitMq/Extensions/`, `RabbitMqEventOptions.cs` and `Runtime/{RabbitMqEventTransport,RabbitMqConsumerHost,EventCorrelationHeaders}.cs`: broker registration, confirmed publish, and per-queue consumer settlement.
- `src/Schemata.Transport.RabbitMq/RabbitMqConnectionOptions.cs` and `Runtime/RabbitMqConnectionProvider.cs`: shared connection ownership.

## In-process provider

Use `UseProducer(p => p.UseInProcess())`. It registers the unified scoped `IEventBus` (`EventBus`) backed by `InProcessEventTransport` using `TryAdd`, preserving application overrides. Static handlers execute directly against the event's runtime type inside the restored publication scope without requiring stable wire names, JSON serialization, or subscription repositories. Add `UseConsumer(c => c.UseInProcess().MatchDynamic(kind))` only when the local scope needs dynamic subscription matching from an `IEventSubscriptionSource`.

## RabbitMQ provider

Use `UseProducer(p => p.UseRabbitMq(...))` to publish through `EventBus` and `RabbitMqEventTransport`, and `UseConsumer(c => c.UseRabbitMq(...))` to start a named `RabbitMqConsumerHost` per queue. Each `UseConsumer` call snapshots its own `RabbitMqEventOptions` and frozen `EventConsumptionScope`: repeated configuration of the same `QueueName` installs that host once, while distinct queue names start independently with isolated exchanges, `EventNames` allowlists, and `MatchDynamic` kinds. Producer and consumer hosts must agree on `RegisterEvent<TEvent>(name)` wire contracts. Selecting `Event.RabbitMq` does not change `IRequestDispatcher`, which stays local unless `Schemata.Dispatch.RabbitMq` is explicitly configured.

### Connection and channel ownership

Event and request/reply services in the same host share the transport's singleton `IRabbitMqConnectionProvider`. It opens a connection on demand and replaces a closed connection when next requested. Each event publication opens its own publisher-confirm channel and disposes it when finished; each `RabbitMqConsumerHost` owns a separate receive channel per session and reconnects with capped backoff after channel shutdown, consumer cancellation, or settlement errors, leaving the shared connection intact. Connection loss does not replay failed publishes or re-acknowledge delivery tags from canceled sessions.

### Event options

| Option | Default | Use |
| --- | --- | --- |
| `ExchangeName` | `schemata.events` | Durable event exchange. |
| `ExchangeType` | `topic` | Supported [exchange types](https://www.rabbitmq.com/docs/exchanges#exchange-types): `topic`, `direct`, `fanout`, or `headers`. |
| `QueueName` | empty (required for consumers) | Explicit durable, non-exclusive, non-auto-deleted queue name. Replicas in one consumer group share a queue; separate groups use distinct queues. |
| `EventNames` | empty (required for consumers) | Explicit, non-empty ordinal allowlist of stable event names accepted by this consumer group. `topic` and `direct` bind each declared name (`topic` rejects `*` and `#` wildcards); `fanout` binds once with an empty key and enforces the allowlist at runtime; `headers` relies on deployer-managed bindings. |
| `PrefetchCount` | `16` | Unacknowledged deliveries allowed per consumer session. |
| `ReconnectInitialDelayMs` / `ReconnectMaxDelayMs` | `1000` / `30000` | Capped backoff delays between consumer sessions. |

The transport accepts `RabbitMqConnectionOptions` for host name, port, credentials, virtual host, connection timeout, heartbeat, and client network recovery. Defaults are `localhost:5672`, `guest/guest`, virtual host `/`, 30,000 ms connection timeout, 60 seconds heartbeat, and 5,000 ms recovery interval. These are connection settings, not an application retry policy.

### Wire contract, publisher confirms, and outcome classification

The producer resolves the stable name from `IEventTypeRegistry.RequireName(actualType)`, serializes the runtime type once via `EventContext.GetPayload()`, and publishes persistent JSON with `mandatory: true` and publisher confirms enabled.

- `BasicProperties.MessageId` carries `EventId`. Inbound deliveries require a non-empty `MessageId` without falling back to `CorrelationId` or generating an ID.
- The routing key identifies the stable event contract; conflicting `BasicProperties.Type` or non-JSON `ContentType` metadata is rejected. Headers and JSON never choose an arbitrary CLR type.
- `EventCorrelationHeaders` carries ordinal business correlation keys (`schemata-cor-*`) and optional `EventSourceSnapshot` headers (`schemata-src-name`, `schemata-src-ts`).
- `MessageContextHeaders` carries ambient execution context such as tenancy and tracing.

Pre-send failures (missing registration, advisor rejection, `OnPublishedAsync` observer failure, connection/channel/exchange preparation, or pre-send cancellation) retain their original cause. After submission, failures throw `EventPublishException` with `EventId` and `Status`:

- `Unroutable`: the broker returned the mandatory message (`PublishException.IsReturn == true`); [mandatory returns precede broker confirms](https://www.rabbitmq.com/docs/confirms#when-publishes-are-confirmed).
- `BrokerRejected`: the broker negatively acknowledged the publish (`PublishException.IsReturn == false`).
- `Unknown`: I/O failure or cancellation after submission left the broker outcome indeterminate; the transport never resends automatically.
- `Confirmed`: the broker confirmed the publish, `OnDeliveredAsync` observers ran in `Order` sequence, and channel cleanup, observation, or publication scope disposal failed afterwards (preserving the exact single exception or causal-order aggregate).

When several stages fail, the send or preparation error comes first, then channel cleanup,
delivered observer errors in `Order`, and execution-scope cleanup. Stages that did not run are absent.
Only confirmed sends invoke delivered observers. Cleanup failures do not change a known broker
outcome or its event ID.

### Consumer validation, settlement, and dead-letter routing

For each delivery, `RabbitMqConsumerHost` copies the non-empty broker body once into owned memory, used for both decoding and later `GetPayload()` reads (including ignored and rejected contexts). In the restored `IMessageExecutionScopeRunner` scope, the host validates the routing key, wire identity, metadata, and JSON with the registered CLR type. The deserialized object must have that exact runtime type. Validation precedes the group’s `EventNames` allowlist check:

- Invalid contracts, metadata, or payloads are finalized via `EventConsumer.ObserveAsync` as `Rejected` and negatively acknowledged without requeue (`BasicNackAsync(..., requeue: false)`), even if the routing key is outside the group's allowlist.
- Valid, registered events outside `EventNames` are finalized via `ObserveAsync` as `Ignored` and acknowledged without running subscription sources, consume advisors, or handlers.
- Valid in-scope events run the shared `EventConsumer.ConsumeAsync` pipeline under the runner's effective token: `Processed`, `Ignored`, and `Handled` acknowledge; `Rejected`, `Failed`, scope restoration failures, and scope disposal failures negatively acknowledge without requeue.

Settlement always waits until the delivery scope finishes disposing and executes serially on the original session's channel using the session token. Because [delivery tags belong strictly to their originating channel](https://www.rabbitmq.com/docs/confirms#delivery-identifiers-delivery-tags), host shutdown or session retirement suppresses both ACK and NACK for that session’s in-flight work. A replacement channel never settles those delivery tags. An execution deadline that expires while the session stays open can still yield a NACK.

Queues are declared without built-in `x-dead-letter-exchange` arguments. Configure dead-letter routing for `requeue: false` rejections through a broker [DLX policy](https://www.rabbitmq.com/docs/dlx#how-dead-lettering-is-configured) so topology policy can evolve without [incompatible queue redeclaration](https://www.rabbitmq.com/docs/queues#declaration-and-property-equivalence).

## Caveats

A restored consumer session resumes receiving; it does not replay failed publishes or retry acknowledgments. A confirmed publish does not imply a consumer processed or acknowledged the delivery, and unacknowledged deliveries can be redelivered by the broker after session drops. Make handlers idempotent where redelivery can occur. `EventRouting.Broadcast` and `EventRouting.CompetingConsumers` control only handler selection within the current consumption scope; use separate durable queues for fan-out across independent consumer groups.

## See also

- [Event dispatch pipeline](dispatch-pipeline.md)
- [RabbitMQ event bus recipe](../../cookbook/rabbitmq-event-bus.md)
- [Dispatch request/reply](../dispatch/overview.md#rabbitmq)
