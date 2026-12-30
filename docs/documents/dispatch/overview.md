# Dispatch

Dispatch sends a request to one handler and returns one response. Use a separate stream contract for results that need a scope across enumeration, and the [event bus](../event/overview.md) for broadcast delivery.

## Where the code lives

- `src/Schemata.Dispatch/Runtime/InProcessRequestDispatcher.cs` and `RequestExecutor.cs`: scoped unary dispatcher, executor pipeline and advisor composition.
- `src/Schemata.Dispatch/MessageContexts.cs` and `Runtime/MessageExecutionScopeRunner.cs`: context capture and execution-scope ownership.
- `src/Schemata.Dispatch/RequestContract.cs` and `RequestContracts.cs`: closed contract registry and codec invocation.
- `src/Schemata.Dispatch/RequestWireJson.cs`, `UnitResponseCodec.cs` and `PublicRequestFailure.cs`: shared payload constraints, Unit responses and public error projection.
- `src/Schemata.Dispatch/Runtime/InProcessStreamDispatcher.cs`: enumeration scopes.
- `src/Schemata.Dispatch.RabbitMq/Runtime/RabbitMqRequestDispatcher.cs`, `DirectReplySession.cs` and `RabbitMqRequestConsumerHost.cs`: broker request/reply session and consumer host.
- `src/Schemata.Dispatch.RabbitMq/Runtime/RequestProtection.cs`, `DefaultRequestCodec.cs` and `DefaultRequestFailureCodec.cs`: envelope protection, payload codec and failure projection.
- `src/Schemata.Dispatch.RabbitMq/RabbitMqRequestOptions.cs` and `RequestDispatchException.cs`: options and transport outcome classification.
- `src/Schemata.Transport.RabbitMq/Runtime/RabbitMqConnectionProvider.cs`: shared broker connection.

## Dispatcher pipeline

`AddDispatch()` installs a scoped `IRequestDispatcher`, defaulting to in-process execution. `IRequestDispatcher` is the single public replacement point for unary requests. Register your own implementation or select the RabbitMQ adapter. In-process sends use the dispatcher's existing provider and do not open a new DI scope. Use `SendAsync(command, ct)` for an `ICommand` with a `Unit` result.

Request types and policies still distinguish reads from writes. A query implements `IQuery<TResponse>`, while a command implements `ICommand` or `ICommand<TResponse>`. Handlers and advisors can be registered for each request and response pair.

| Request | Advisors before the handler |
| --- | --- |
| Plain `IRequest<TResponse>` | The keyed stage at `RequestPipelineStages.Validation`, if registered. Unkeyed wraps are not resolved. |
| `ICommand`, `ICommand<TResponse>`, or `IQuery<TResponse>` | Unkeyed `IRequestPipelineAdvisor<TRequest,TResponse>` wraps in ascending `Order`, with keyed validation inserted after wraps of the same order. |

Before segments run toward the handler; after segments unwind in reverse. A wrap can return a result or throw without invoking its continuation. An unkeyed send resolves exactly one `IRequestHandler<TRequest,TResponse>` at the continuation tail; zero or multiple registrations fail only when that tail is reached. `IRequestExecutor` runs root and nested pipelines on the execution side and can select one keyed handler at the same tail while retaining the same advisor rules. See [Validation](../validation.md) for activation.

A revocable `RequestContinuation<TRequest,TResponse>` admits the handler at most once. Abandoning it before admission prevents the handler from running. When a separate actor Ask carries the continuation, cancellation can end the caller's wait even while the admitted handler is blocked in synchronous work. The actor turn still owns its execution and cleanup.

The single-admission rule does not apply to ordinary advisor continuations. Direct dispatch and calls into the current actor turn invoke the handler inline and cannot detach from synchronous handler work.

## Dispatch context

Each dispatch creates one `AdviceContext` from its provider and passes it to wraps and the handler. A nested dispatch creates a different context, even if it uses the same provider. Pass the context explicitly to handler-local advice; it carries the service provider, not application state.

## Scoped execution

`MessageContexts.Capture` runs the registered propagators against the sending provider and records string-valued metadata. `CaptureAsync` handles capture from a root provider with a temporary async scope and can recapture after an execution-scope transition. Neither API serializes a DI scope or `AdviceContext`.

`IMessageExecutionScopeRunner.RunAsync<T>` creates a scope through the configured factory, restores its propagators, invokes work with the final provider, then disposes the scope. A restore or body failure still triggers disposal. When both work (or restore) and cleanup fail, the runner throws `AggregateException(body, cleanup)`; a result is returned only after successful cleanup. Event delivery, RabbitMQ inbound delivery and scheduled work use this boundary. Actor callbacks and streams own their scopes directly.

## Method envelopes

`ResourceMethodRequest<TEntity,TRequest,TResponse>` carries a custom method verb, optional instance name, payload and principal into dispatch. `ResourceMethodForwardHandler` copies the principal to an inner `IRequestPrincipal` and dispatches it. Methods that need the Resource handler stages use `ResourceMethodDispatchHandler`. See [Custom methods](../resource/custom-methods.md).

## Scoped streams

`AddSchemataStreams()` installs an in-process `IStreamDispatcher`. Each started enumeration owns a fresh execution scope, and each move uses its captured principal and that scope until disposal. Register one `IStreamRequestHandler<TRequest,TItem>` per stream contract. See [Streams](streams.md) for capture, cancellation, validation and the transport adapters.

## RabbitMQ

`AddRabbitMqRequestDispatcher` selects RabbitMQ for `IRequestDispatcher` regardless of whether it is registered before or after `AddDispatch()` or business capabilities. An explicit application registration of `IRequestDispatcher` takes precedence. Call `AddRabbitMqTransport()` unless another feature installs the shared transport.

Register each broker request on both sender and receiver with `services.AddRequestContract<TRequest, TResponse>(wireName)`. The catalog maps one closed request type and response type to one case-sensitive routing key. Identical registrations share a catalog entry; conflicting registrations fail when the catalog resolves. Register execution handlers separately on the receiving host. Sending an unregistered request or mismatched response type fails before contacting the broker.

[Identity](../identity.md#credential-issuance-and-renewal) and [Authorization](../authorization.md#endpoints) contribute built-in contracts from their registered handlers. Their domain codecs carry public errors and the originating host’s endpoint effects on the same reply contract.

Mounted custom methods draw their contracts from the final Resource registration. Verbs sharing the same closed entity, request and response types use one contract; the request still carries the actual verb. A capability with a standalone entry can contribute its own contract when that closure is not mounted. See [Report transports](../report/transports.md#remote-methods).

### Trust domains and Data Protection keys

`RequestProtection` encrypts and authenticates every request and reply envelope with ASP.NET Core Data Protection under purpose chain `Schemata.Dispatch.RabbitMq.v1` -> `RabbitMqRequestOptions.ServiceName` -> `request` or `reply`. `ServiceName` is required and separates trust domains; senders and workers serving the same trust domain share both `ServiceName` and an ASP.NET Core Data Protection key ring, while distinct trust domains use distinct `ServiceName` values and isolated key rings.

Each protected envelope binds the contract name, correlation ID, absolute UTC deadline, captured `MessageContext`, verified `RequestIdentity` (when the request implements `IRequestPrincipal`), and JSON body. `MaxEnvelopeBytes` defaults to `4 * 1024 * 1024` bytes (4 MiB) and is checked before unprotecting inbound frames and after protecting outbound frames.

The default RabbitMQ codec preserves explicit `null` properties in requests and responses, including required nullable members and members with non-null initializers. This null-handling override is local to the default codec; HTTP JSON and registered closed codecs keep their own serialization options. The default codec also preserves dictionary keys. On decode, the verified envelope supplies the principal for both class and struct requests, preserving the distinction between an authenticated caller, an anonymous principal, and no principal.

The shared `RequestWireJson` modifier excludes the property that implements `IRequestPrincipal.Principal` from the body and rejects other payload members of type `Type`, `Delegate`, `IServiceProvider`, `MemberInfo`, `Assembly`, or `ClaimsPrincipal`. The default codec and registered closed codecs that use this modifier, including the Resource method codec, follow the same member-selection rules.

### Restricted connections and TLS

The default `RabbitMqConnectionProvider` builds `ConnectionFactory` from `RabbitMqConnectionOptions` (`HostName`, `Port`, `UserName`, `Password`, `VirtualHost`, `ConnectionTimeoutMs`, `HeartbeatSeconds`, and `NetworkRecoveryIntervalMs`) and leaves TLS unconfigured. Production deployments register a custom `IRabbitMqConnectionProvider` configured with TLS, server certificate validation, credentials from secret storage, and least-privilege broker accounts scoped by virtual host, exchange, and queue permissions:

- **Sender accounts** declare and publish to `ExchangeName` (default `schemata.requests`) and consume RabbitMQ Direct Reply-To (`amq.rabbitmq.reply-to`).
- **Worker accounts** declare the same exchange, declare and consume their owned `QueueName`, bind the queue to the exchange, and publish replies to the default exchange (`""`) targeting the caller's `amq.rabbitmq.reply-to.*` address.

### Queue ownership and consumer lifecycle

Setting a nonempty `QueueName` activates `RabbitMqRequestConsumerHost`. Each consumer session declares a durable, non-exclusive, non-auto-deleted queue on `ExchangeName` (`ExchangeType` defaults to `direct`), applies `PrefetchCount` (default `16`), and binds either every contract in `RequestContracts.All` or the explicit subset listed in `ConsumerContracts`. Assign each queue solely to workers authorized to serve its bound contracts so unrelated consumers cannot steal or reject frames.

For each inbound delivery, the consumer validates the routing key, correlation ID, `amq.rabbitmq.reply-to.` prefix, `application/octet-stream` content type, Data Protection envelope, and remaining deadline before opening an execution scope via `IMessageExecutionScopeRunner.RunAsync`. The consumer invokes `RequestContract.InvokeAsync` in that scope, applies the same advisor and handler rules as in-process dispatch, and disposes the scope before publishing the protected reply.

After session loss, the consumer reconnects with exponential backoff (`ReconnectInitialDelayMs` to `ReconnectMaxDelayMs`) while the old generation drains. Delivery callbacks and acknowledgements stay on their original generation. Normal shutdown waits for every generation to finish delivery work, scope disposal and channel cleanup. Expiring the host's stop budget cancels the wait; the running consumer still owns its unfinished cleanup.

### Publisher confirms and Direct Reply-To

`DirectReplySession` manages one active broker channel per generation with publisher confirmations and tracking enabled, enforces `MaxInFlight` (default `32`) and `RequestTimeoutMs` (default `30_000`), consumes `amq.rabbitmq.reply-to` with `autoAck: true`, and publishes requests with `DeliveryModes.Persistent` and `mandatory: true`.

Publisher confirms and Direct Reply-To have distinct delivery guarantees:

- **Request publication** uses broker confirms and mandatory routing. Unroutable returns, pre-publish channel retirement, full concurrency capacity, and expired deadlines before publish fail with `RequestDispatchException` carrying `DispatchOutcome.NotSent`.
- **Reply delivery** uses RabbitMQ Direct Reply-To, which is transient and at-most-once. Replies are unqueued and lost if the reply channel, connection, or caller wait terminates before delivery.

Once publishing starts, the first terminal event determines the caller's result: a trusted reply, caller cancellation, deadline expiry, session retirement, or publication failure. A successful publish confirmation leaves the caller waiting for a trusted reply. If the caller's wait ends while publishing is still in progress, the exchange retains its `MaxInFlight` slot and channel write lock until publishing exits. Caller cancellation, the deadline, and session retirement can still signal cancellation to the publisher. Late replies and publication failures cannot change the caller's result.

### Lost replies, redelivery and reconciliation

RabbitMQ request dispatch does not provide exactly-once execution. Transport failures classify into two `DispatchOutcome` values on `RequestDispatchException`:

- `DispatchOutcome.NotSent`: the request did not reach a worker queue.
- `DispatchOutcome.Unknown`: the request may have been delivered to or executed by a worker, but the caller has no usable business outcome. Indeterminate publish confirmations, channel or connection shutdown after publish, timeouts, lost replies, worker cancellation, internal errors, and post-execution encoding or scope-disposal failures can all report `DispatchOutcome.Unknown`. Dispatch does not resend or fall back to the local handler.

Explicit caller cancellation (`CancellationToken`) ends the local wait without cancelling or rolling back remote execution. When a worker commits state and then loses its channel before acknowledging (`BasicAckAsync`), the broker can redeliver the unacknowledged delivery to another worker; when a worker negatively acknowledges without requeue (`BasicNackAsync(..., requeue: false)`) after an error or reply-publish failure, the frame is discarded while state may already have committed. Applications own idempotency keys, deduplication, and post-failure state reconciliation (such as Resource idempotency reservations or querying domain state by request identifier) rather than issuing blind retries.

### Failure projection

The RabbitMQ adapter tries registered `IRequestFailureCodec` implementations in registration order. Domain codecs use `RequestFailureKinds.Domain` and own their detail tags. `PublicRequestFailure` handles allowlisted `SchemataException` types and public details (`ErrorInfoDetail`, `BadRequestDetail`, `PreconditionFailureDetail`, `QuotaFailureDetail`, `ResourceInfoDetail`, and representable `RetryInfoDetail`). The worker acknowledges a domain failure after publishing its protected reply; the caller reconstructs a recognized failure as an exception. The default projection excludes raw exception messages, `Exception.Data`, stack traces, debug info, and worker request IDs. Malformed failures, unprojected exceptions, worker cancellation, and scope-cleanup failures surface as `RequestDispatchException` with `DispatchOutcome.Unknown`.

Validation failures preserve the message template key separately from the public reason so the receiving host can render the message with the projected arguments. The default projection omits out-of-range retry guidance on encode and rejects a failure containing out-of-range retry ticks on decode.

Dispatch encodes a `Unit` response as `{}` and accepts only an empty JSON object for that response type. A protected reply with a malformed success body leaves the caller with `DispatchOutcome.Unknown`; a worker may already have committed. Dispatch does not resend. `null` remains valid for nullable payload types.

### Independence from events and streams

Enabling `AddRabbitMqRequestDispatcher` leaves `IEventBus` unaffected; event delivery stays in-process unless [Event RabbitMQ](../event/providers.md#rabbitmq-provider) is separately configured. The RabbitMQ dispatcher rejects unary response contracts implementing `IAsyncEnumerable<T>` before opening the broker connection. Use the separate [stream entry point](streams.md) (`IStreamDispatcher`) for scoped enumeration from HTTP, gRPC, or other callers.

## See also

- [Dispatch guide](../../guides/dispatch.md)
- [Advice pipeline](../core/advice-pipeline.md)
- [Transport surfaces](../transport-surfaces.md)
