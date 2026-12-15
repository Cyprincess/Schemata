# Event providers

Choose an in-process bus for local handler execution within a publish call, or RabbitMQ for delivery across processes. The provider choice changes which operation reports success and which failures the publisher can observe.

## Where the code lives

- `src/Schemata.Event.Foundation/Builders/EventProducerBuilder.cs` and `Runtime/InProcessEventBus.cs`: local producer and dispatcher.
- `src/Schemata.Event.RabbitMq/Extensions/`, `RabbitMqEventOptions.cs` and `Runtime/`: broker registration, publish and receipt.
- `src/Schemata.Transport.RabbitMq/RabbitMqConnectionOptions.cs` and `Runtime/RabbitMqConnectionProvider.cs`: shared connection ownership.

## In-process provider

Use `UseProducer(p => p.UseInProcess())`. It registers a scoped `IEventBus` and `IEventDispatchContext`. `UseConsumer(c => c.UseInProcess())` also registers the dispatch context and starts no background service. Configure repositories and tables for `SchemataEvent` (audit) and `SchemataEventSubscription` (lookup), plus the event audit name advisor. The local provider can invoke handlers without subscription rows, but it still resolves and queries the subscription repository.

## RabbitMQ provider

Use `UseProducer(p => p.UseRabbitMq(...))` to register the producer and `UseConsumer(c => c.UseInProcess().UseRabbitMq(...))` on the receiver. The receiver's `UseInProcess()` registers its dispatch context. Both producer and consumer need the same event wire-name contract; install audit storage where the built-in observer is active. The receiving host also needs its subscription repository and matching persisted rows. Use one intended `IEventBus` registration per host: provider registrations fill the interface with `TryAdd`.

### Connection and channel ownership

Event and request/reply services in the same host share the transport's singleton `IRabbitMqConnectionProvider`. It opens a connection on demand and replaces a closed connection when next requested. Each event publication opens its own confirm channel; a consumer session owns its separate receive channel and retries broken sessions with backoff. The shared connection provider is disposed with the host. Connection loss does not replay a failed producer call.

### Event options

| Option | Default | Use |
| --- | --- | --- |
| `ExchangeName` | `schemata.events` | Durable event exchange. |
| `ExchangeType` | `topic` | The consumer binds with `#`. Keep a topic exchange for wildcard delivery. |
| `QueueName` | `schemata.consumer` | Durable consumer queue. Replicas with the same queue name share deliveries; use separate queues for independent subscriptions across applications. |
| `PrefetchCount` | `16` | Unacknowledged deliveries allowed per consumer. |
| `DeadLetterExchange` | `schemata.events.dlx` | Durable topic dead-letter exchange; an empty value omits the built-in declaration and queue argument. |
| `DeadLetterRoutingKey` | empty | Replacement dead-letter routing key when configured. |
| `ReconnectInitialDelayMs` / `ReconnectMaxDelayMs` | `1000` / `30000` | Consumer session reconnect delays. |

The transport accepts `RabbitMqConnectionOptions` for host name, port, credentials, virtual host, connection timeout, heartbeat and client network recovery. Defaults are `localhost:5672`, `guest/guest`, virtual host `/`, 30,000 ms connection timeout, 60 seconds heartbeat and 5,000 ms recovery interval. These are connection settings, not the event dispatch retry policy.

### Publisher confirms and consumer acknowledgements

The producer sends persistent JSON with the event wire name as the routing key and requests mandatory routing. It awaits the [publisher confirm](https://www.rabbitmq.com/tutorials/tutorial-seven-dotnet#strategy-1-publishing-messages-individually), then its producer-side observers. This is separate from [consumer acknowledgement](https://www.rabbitmq.com/docs/confirms#are-publisher-confirms-related-to-consumer-delivery-acknowledgements). The consumer acknowledges after successful dispatch and scope cleanup, or acknowledges and drops a known event without a matching subscription. It negatively acknowledges unknown event types and processing failures without requeueing. See [the dispatch pipeline](dispatch-pipeline.md#consume-path) for the conditions.

### Dead-letter routing

The consumer declares the configured dead-letter exchange and sets `x-dead-letter-exchange` on the source queue. Supply a receiving queue and binding for the exchange if dead letters must be retained. A rejection without requeue is [dead-lettered only when configured](https://www.rabbitmq.com/docs/dlx#routing-dead-lettered-messages). The broker uses the original key unless a replacement is set. Plan topology changes deliberately: a [queue redeclaration with incompatible properties](https://www.rabbitmq.com/docs/queues#declaration-and-property-equivalence) fails instead of changing the live queue.

## Caveats

A restored consumer session is not an automatic publish retry. Neither a confirmed publish nor a recorded audit row means a handler ran, and broker interruptions can leave an outcome ambiguous. Make business handlers idempotent where deliveries may repeat. Messaging request/reply shares the connection but uses separate exchanges, queue bindings, wire-name registry and correlation state.

## See also

- [Event dispatch pipeline](dispatch-pipeline.md)
- [RabbitMQ event bus recipe](../../cookbook/rabbitmq-event-bus.md)
- [Messaging request/reply](../messaging/overview.md#rabbitmq)
