# Scoped streams

A stream owns its handler scope from the first move through iterator disposal. Use this contract for incremental results instead of returning a lazy sequence from a unary request handler.

## Where the code lives

- `src/Schemata.Messaging.Skeleton/Runtime/InProcessStreamDispatcher.cs`: capture, iteration and cleanup.
- `src/Schemata.Transport.Http/Extensions/StreamEndpointExtensions.cs` and `ApplicationBuilderExtensions.cs`: HTTP POST binding, response frames and exception middleware.
- `src/Schemata.Transport.Grpc/StreamRegistration.cs` and `StreamService.cs`: gRPC model, method binding and item writes.
- `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs` and `MappedGrpcServiceDescriptorContributor.cs`: status mapping and reflection.

## Enumeration lifetime

Call `AddSchemataStreams()` and register one `IStreamRequestHandler<TRequest,TItem>` for an `IStreamRequest<TItem>`. `IStreamDispatcher.Stream(request, principal, ct)` captures message metadata and clones the supplied principal before returning a cold sequence. It retains the request object, so treat the payload as immutable. A never-started enumerator acquires no scope.

Each enumerator gets its own principal copy. Its first move creates the selected execution scope and one `AdviceContext`, restores message context into that provider, and builds the advisor/handler iterator. Later moves reuse that provider. Distinct enumerators may run concurrently; serialize moves and disposal on a single enumerator. Invocation and enumeration cancellation are combined when both tokens can cancel and differ.

`IStreamPipelineAdvisor<TRequest,TItem>` wraps the iterator in ascending `Order`; the keyed validation stage, if present, runs after wraps of the same order. Advisors may reject before the handler is resolved. Completion, failure or early disposal releases the iterator before releasing its scope. If iteration and cleanup both fail, both failures are retained. Cancellation is cooperative: dispose an enumerator you stop reading.

## HTTP newline-delimited JSON

`MapSchemataStream<TRequest,TItem>(pattern)`, from `Schemata.Transport.Http`, maps a POST using a body-bound request, `HttpContext.User` and `RequestAborted`. Add authorization metadata to the endpoint if the application requires it. The adapter uses these frames, one JSON value per line:

| Frame | When it is written |
| --- | --- |
| `{"item":{…}}` | For each produced item. Its value has the item's JSON shape. |
| `{"complete":true}` | After iteration and disposal succeed, including for an empty stream. |
| `{"error":{…}}` | On failure after the response starts, if the connection can still carry the frame. This is a structured error envelope; the HTTP status is already committed. |

The first move and first item serialization occur before starting the response. An earlier failure is passed to the host's exception middleware if configured. A missing dispatcher or a synchronous `NotSupportedException` from `Stream` yields [501 Not Implemented](https://www.rfc-editor.org/rfc/rfc9110.html#section-15.6.2). A failure from lazy enumeration is handled as a producer failure instead. On observed request cancellation the adapter disposes the enumerator and aborts the response. The adapter writes and flushes each frame before requesting the next item; it reuses a frame buffer rather than buffering the sequence.

## gRPC server streams

Use `AddSchemataGrpcStream<TRequest,TItem>(serviceName, methodName)` and map the corresponding service with `MapSchemataGrpcStream<TRequest,TItem>()`. The adapter passes the authenticated HTTP principal and call token to the dispatcher and awaits each gRPC message write before asking for another item.

The shared stream model supplies marshallers and mapped method metadata. If reflection is mapped, the descriptor contributor groups methods by that model and service name. Generated stream descriptors use proto2 field presence; mapped proto-first descriptors are obtained separately from their generated binding metadata.

A missing dispatcher or a synchronous `NotSupportedException` from `Stream` returns `UNIMPLEMENTED`. The shared interceptor preserves `RpcException`, maps `SchemataException` to status and structured detail trailers, and maps `OperationCanceledException` with a cancelled call token to `CANCELLED`; unhandled failures become `INTERNAL`. A failure after items were written terminates the RPC with an error status rather than an application-level error item.

## Transport conventions

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [NDJSON serialization and media type](https://github.com/ndjson/ndjson-spec#3-functional-specification) | **Enforced** by the default output path: UTF-8 JSON followed by LF, an unindented serializer-options clone, and `application/x-ndjson`. Custom converters control the values they write. | **Not applicable**; items are gRPC messages. |
| [gRPC response framing and terminal status](https://github.com/grpc/grpc/blob/master/doc/PROTOCOL-HTTP2.md#responses) | **Not applicable** to the POST endpoint. The application framing uses a terminal JSON record. | **Enforced** by the gRPC server transport; the adapter writes messages and the interceptor supplies failure status and, when built, details. |
| Unsupported streaming dispatch | **Enforced** at adapter entry: 501 for a missing dispatcher or one that rejects the call synchronously. | **Enforced** at adapter entry: `UNIMPLEMENTED` for the same conditions. Neither adapter treats an exception raised later by iteration as unsupported dispatch. |
| Endpoint authorization and application stream policy | **Application responsibility**; configure endpoint authorization and use stream advice for additional policy. | **Application responsibility**; configure endpoint authorization and use stream advice for additional policy. |

## Caveats

Consume the terminal HTTP frame or the gRPC completion status before treating a partial result as complete. Neither transport can roll back items already sent. Propagated stream context is execution metadata, not caller authentication.

## See also

- [Messaging](overview.md)
- [Transport surfaces](../transport-surfaces.md)
- [Validation](../validation.md)
