# Event dispatch pipeline

`EventBus` and `EventConsumer` provide one publication and consumption pipeline shared by the in-process and RabbitMQ transports. Every publish and consume step runs inside a scope restored through `IMessageExecutionScopeRunner`.

## Where the code lives

- `src/Schemata.Event.Foundation/Runtime/`: `EventBus.cs`, `EventConsumer.cs`, `InProcessEventTransport.cs`, `EventPublishConfirmation.cs`, `EventPublishException.cs`, and `RepositoryEventSubscriptionSource.cs`.
- `src/Schemata.Event.RabbitMq/Runtime/`: `RabbitMqEventTransport.cs`, `RabbitMqConsumerHost.cs`, and `EventCorrelationHeaders.cs`.
- `src/Schemata.Entity.Event/Advisors/AdviceCommittedPendingEvents.cs`: post-commit publication of buffered entity events.

## Publish path

`EventBus` captures `MessageContext` from the caller's `IServiceProvider`, generates a fresh `EventId`, copies non-empty business correlation keys with `StringComparer.Ordinal`, snapshots `EventSourceSnapshot` when a source overload is used, and runs inside `IMessageExecutionScopeRunner.RunAsync`:

1. **Event context:** looks up the optional wire name via `IEventTypeRegistry.GetName(actualType)` and wires a lazy, cached `EventContext.GetPayload()` delegate that serializes the event's runtime type to UTF-8 JSON only on first read by a transport or observer. Local static delivery serializes only if an observer or advisor reads the payload.
2. **Publish advice:** runs `IEventPublishAdvisor` with an `AdviceContext` for the restored scope. `Continue` proceeds, `Handle` returns without notifying observers or calling the transport, and `Block` throws an `InvalidOperationException`.
3. **Published observers:** runs `IEventLifecycleObserver.OnPublishedAsync` in DI registration order before calling `IEventTransport.PublishAsync`. An exception stops publication before the transport runs.
4. **Transport and broker confirmation:** invokes `IEventTransport.PublishAsync(context, message, provider, confirmation, token)`.
   - `InProcessEventTransport` executes `EventConsumer.ConsumeAsync` in the same restored scope and never marks `confirmation` confirmed.
   - `RabbitMqEventTransport` publishes with publisher confirms and `mandatory: true`, classifying post-submit broker returns (`Unroutable`), negative acknowledgments (`BrokerRejected`), and indeterminate I/O or cancellation failures (`Unknown`) via `EventPublishException`. As soon as the broker confirms, it calls `confirmation.Confirm()`.
5. **Post-confirmation observation:** when `confirmation.IsConfirmed` is `true`, `EventBus` runs all `OnDeliveredAsync` observers in ascending `Order`, even if channel disposal threw. Any transport cleanup, observer, or publication scope disposal failure after confirmation propagates wrapped in `EventPublishException(EventPublishStatus.Confirmed, eventId, ...)` in causal order without resending.

## Consume path

`EventConsumer.ConsumeAsync(context, scope, services, ct)` runs inside the restored scope:

1. **Validate identity and contract:** a valid event instance and non-empty ID are required. If a wire name is supplied, it must resolve to the exact runtime CLR type of the event. Unnamed static local events can still dispatch by CLR type. A rejected delivery skips advice, matching, and handlers.
2. **Match once and run advice:** only scopes with enabled subscription kinds resolve `IEventSubscriptionSource` and invoke `MatchAsync(scope, eventType, correlation, ct)`. The coordinator passes the returned collection (or an empty collection for a static scope) and the restored scope's new `AdviceContext` to `IEventConsumeAdvisor`. `Continue` proceeds; `Handle` returns `Handled`; `Block` records `Rejected` with an error.
3. **Select and invoke:** the event's runtime type selects typed handlers first, then catch-all handlers, in their respective registration order. Instance deduplication occurs before adapters are applied. A dynamic handler is eligible when its kind appears in the projection, and each matched kind must have an eligible handler. Broadcast invokes all eligible handlers; competing mode invokes the first. Each selected handler receives the original event, the same match projection and `AdviceContext`, and the effective cancellation token.
4. **Ordered finalization:** `OnConsumedAsync` observers run in ascending `Order` (preserving DI registration order for equal `Order`). If an observer throws, subsequent observers still run and see `EventConsumptionStatus.Failed` with the accumulated failures. After all observers finish, a single failure rethrows via `ExceptionDispatchInfo` and multiple failures throw an `AggregateException` in causal order. Recursive aggregation keeps even an empty aggregate as a failure.

`EventConsumer.ObserveAsync(context, result, services, ct)` runs the same ordered finalization without matching, advice, or handlers—used by `RabbitMqConsumerHost` for rejected malformed deliveries and valid out-of-scope events.

| Stage | In process | RabbitMQ |
| --- | --- | --- |
| Contract and allowlist check | Unnamed static local events are allowed; a supplied name must resolve to the exact event type, and dynamic scopes require a registered name. | Validates routing key, registry lookup, `MessageId`, `Type`/`ContentType`, source headers, and decoded CLR type **before** checking the group's `EventNames` allowlist. Invalid deliveries finalize via `ObserveAsync` as `Rejected` and NACK; valid out-of-scope deliveries finalize as `Ignored` and ACK without calling match sources, advice, or handlers. |
| Scope lifetime | Reuses the restored publication scope; `EventBus` awaits handlers, observers, and scope disposal. | Restores a dedicated scope per delivery; channel ACK or NACK runs serially on the original channel **after** the delivery scope finishes disposing. |
| Failure propagation | Throws the original failure (or causal aggregate) back to the `PublishAsync` caller. | `Processed`, `Ignored`, and `Handled` ACK; `Rejected`, `Failed`, scope restoration failure, and scope disposal failure NACK (`requeue: false`) on the original session if still valid. Host/session cancellation sends neither ACK nor NACK. |

## Subscriptions and routing

`SchemataEventSubscription` in Foundation stores `Kind`, `EventType`, optional `Element`,
`CorrelationFilter`, `Target`, `Token`, and `SubscriptionId`. `UseRepositorySubscriptions()` registers the
default scoped source only if the application has not already provided one. It queries by event
name and checks kind membership and ordinal correlation pairs before returning the matching
projections. An empty filter matches all correlations for that event in an enabled kind. Flow
interprets the target, token, and element fields from the handler's `matches` argument.

## Delivery and transaction boundaries

`Schemata.Entity.Event` registers `AdviceCommittedPendingEvents<TEntity>` as an open-generic `IResourceMutationCommittedAdvisor<TEntity>` in the resource commit phase (`Orders.Max - 1_000`). `ValidateAsync` and `RollbackAsync` neither persist rows nor publish events. For `MutationResult.Applied`, `Prepare` captures the entity without draining its buffer; only after the unit of work commits does the callback call `DequeuePendingEvents()` and publish sequentially. A publish failure stops that callback loop without rolling back the committed write or retrying remaining events, while preserving other eligible commit sinks under the unit-of-work contract.

## See also

- [Event overview](overview.md)
- [Provider registration and topology](providers.md)
- [Domain events recipe](../../cookbook/domain-events.md)
- [Pending entity events](../entity/pending-events.md)
