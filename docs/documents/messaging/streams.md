# Scoped streams

An `IStreamDispatcher` returns an async sequence. Calling `Stream` captures the caller and
message context. Each enumeration has independent cancellation, handler resolution and disposal.

1. The first `MoveNextAsync` opens a message execution scope and restores captured context.
2. The dispatcher resolves ordered stream advisors, the keyed validation stage and the handler
   from that scope. Moving the enumerator drives the handler.
3. Completion, cancellation or failure releases the inner enumerator and execution scope.
   Use `await foreach` or explicitly dispose the enumerator when abandoning a result early.

Source: `src/Schemata.Messaging.Skeleton/Runtime/InProcessStreamDispatcher.cs`.
