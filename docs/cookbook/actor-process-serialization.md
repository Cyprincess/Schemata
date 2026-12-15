# Serialize Flow process writes

## What you'll build

Route concurrent commands for one Flow process through the same in-process mailbox. Each turn reads the process after the previous turn finishes, so the second command handles current process state rather than a snapshot taken before the first write.

## Prerequisites

- A working [Flow application](../guides/flow.md) with the `EnrollmentProcess` example and its registered repositories.
- The `Schemata.Actor.Foundation` and `Schemata.Flow.Actor` packages.

## Step 1: Enable the runtime and the Flow bridge

In the existing `UseSchemata` callback, enable the concrete actor runtime and add `UseActor()` to the Flow builder:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.StateMachine.Extensions;

// Inside the UseSchemata callback.
schema.UseActor();
schema.UseFlow()
      .UseStateMachine()
      .UseActor()
      .MapHttp()
      .Use<EnrollmentProcess>();
```

Keep the existing repositories from the guide. The Flow builder call installs the adapter; the top-level call installs the concrete actor runtime that the adapter needs.

## Step 2: Send mutations through the public entry point

Keep the same HTTP endpoints, Flow facade or unkeyed request dispatcher. The adapter wraps `CompleteActivityRequest`, `CorrelateMessageRequest`, `RunEventRequest`, `DeliverSignalRequest`, `TerminateProcessRequest` and `CancelTokenRequest`. It uses the process canonical name as the actor key. Start creates a new process without the mailbox; the throw-signal coordinator uses the wrapped delivery command per target.

The wrapper routes and captures context in the caller's scope, then sends an Ask. The actor turn restores that context, resolves the existing keyed Flow handler in its own scope, and lets that handler read and write the process. Dispatcher wraps run on the caller side. The turn does not repeat them when calling the keyed handler.

## Step 3: Verify concurrent completion

Start one new enrollment process and wait for the `Review` activity. Before any completion, send two copies of the following request concurrently to the **same host instance**, replacing `p1` with the final segment of the process name:

```http
POST /v1/processes/p1:complete
Content-Type: application/json

{}
```

Read the process transitions, and compare with the count before the requests:

```http
GET /v1/processes/p1/transitions
```

Expect one additional transition out of `Review`. The later turn sees the process after the earlier completion. Its response follows the engine's handling of an already-advanced process, rather than a concurrency error caused by these two turns reading the same old timestamp. Other writers can still cause a conflict. A second process has a separate mailbox; this bridge does not order its commands against the first process.

## Common pitfalls

- **Calling the keyed default directly.** Resolving that registration outside the actor turn bypasses serialization. Call the public Flow facade, transport, or unkeyed dispatcher instead.
- **Expecting ordering across application replicas.** Each replica has its own runtime. Retain persistence concurrency controls and treat mailbox acceptance as volatile.

## See also

- [Actor runtime and adapters](../documents/actor/overview.md)
- [Flow runtime](../documents/flow/runtime.md)
