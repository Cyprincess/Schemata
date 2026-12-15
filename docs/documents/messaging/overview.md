# Messaging

Messaging dispatches a request to one handler and returns one response. Use a separate stream contract for results that need a scope across enumeration, and the [event bus](../event/overview.md) for broadcast delivery.

## Where the code lives

- `src/Schemata.Messaging.Skeleton/Runtime/InProcessRequestDispatcher.cs`: scoped unary dispatcher and advisor composition.
- `src/Schemata.Messaging.Skeleton/MessageContexts.cs` and `Runtime/MessageExecutionScopeRunner.cs`: context capture and execution-scope ownership.
- `src/Schemata.Messaging.Skeleton/Runtime/InProcessStreamDispatcher.cs`: enumeration scopes.
- `src/Schemata.Messaging.RabbitMq/Runtime/RabbitMqRequestTransport.cs` and `RabbitMqRequestConsumerHost.cs`: broker request/reply.

## Dispatcher pipeline

`AddInProcessRequestDispatcher()` registers the concrete dispatcher as scoped and fills vacant `IRequestDispatcher`, `ICommandDispatcher` and `IQueryDispatcher` slots with aliases to that instance. `SendAsync` uses the dispatcher's existing provider; the call does not open a new DI scope. Commands without a result use `Unit`.

| Request | Advisors before the handler |
| --- | --- |
| Plain `IRequest<TResponse>` | The keyed stage at `RequestPipelineStages.Validation`, if registered. Unkeyed wraps are not resolved. |
| `ICommand`, `ICommand<TResponse>`, or `IQuery<TResponse>` | Unkeyed `IRequestPipelineAdvisor<TRequest,TResponse>` wraps in ascending `Order`, with keyed validation inserted after wraps of the same order. |

Before segments run toward the handler; after segments unwind in reverse. A wrap can return a result or throw without invoking its continuation. An unkeyed send resolves exactly one `IRequestHandler<TRequest,TResponse>` at the continuation tail; zero or multiple registrations fail only when that tail is reached. The concrete dispatcher's keyed overload selects one keyed handler at the same tail and retains the same advisor rules. See [Validation](../validation.md) for activation.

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

`AddRabbitMqRequestDispatcher` fills the same outbound slots with `TryAdd`; register it before capability defaults, and call `AddRabbitMqTransport` unless another RabbitMQ feature registers that transport. Each request type requires a wire-name binding. All scoped facades share the transport's exclusive reply queue and correlation tracker. A nonempty consumer queue name enables inbound processing: receipt creates a message execution scope and runs the concrete `InProcessRequestDispatcher`, not the outbound interface. The local pipeline applies the same plain-request or command/query advisor rules as above.

The broker facade rejects unary response contracts implementing `IAsyncEnumerable<T>`. RabbitMQ supplies no stream dispatcher; HTTP and gRPC can still use the separately installed in-process stream dispatcher. Broker request/reply is independent of [event publishing](../event/providers.md#rabbitmq-provider).

## See also

- [Messaging guide](../../guides/messaging.md)
- [Advice pipeline](../core/advice-pipeline.md)
- [Transport surfaces](../transport-surfaces.md)
