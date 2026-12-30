# Flow with events

## What you'll build

Complete an order review to arm a message and a signal catch. Publish a correlated message to advance only the targeted token, then use a separate instance to verify the broadcast signal branch.

## Prerequisites

- The host, repository mappings, and consumer name generation from the [Flow guide](../guides/flow.md).
- A repository for `SchemataEventSubscription` that can join the Flow unit of work, plus an application `IRepositoryAddAdvisor<SchemataEventSubscription>` assigning each row's `Name`.
- `Schemata.Flow.Event` and `Schemata.Flow.Http`. The subscription entity is in `Schemata.Event.Foundation.Entities`.

## Step 1: Define the event types

```csharp
using Schemata.Event.Skeleton;

public sealed class PaymentReceived : IEvent;
public sealed class SystemShutdown : IEvent;
```

The process catch defines whether the bus event is delivered as a message or signal.

## Step 2: Model competing catches

```csharp
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;

public sealed class OrderProcess : ProcessDefinition
{
    public UserTask Review { get; } = null!;
    public EndEvent Fulfilled { get; } = null!;
    public EndEvent Cancelled { get; } = null!;
    public Message Pay { get; } = null!;
    public Signal Shutdown { get; } = null!;

    public OrderProcess()
    {
        Pay.Name = "orders/payment-received";
        Shutdown.Name = "system/shutdown";

        this.Start().Go(Review);
        this.During(Review).Await(
            this.On(Pay).Go(Fulfilled),
            this.On(Shutdown).Go(Cancelled));
    }
}
```

`.Await(...)` creates an event-based gateway with one intermediate catch per branch. Set the catch names to the same stable wire names registered on the event bus; dynamic matching compares the event's stable name and `CorrelationFilter` against stored subscriptions.

## Step 3: Register the process and bus routing

Opt the consumption scope into `MatchDynamic(FlowConstants.EventSubscriptions.Kind)` so Flow's dynamic handler receives matched projections:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.Skeleton;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseEvent()
          .RegisterEvent<PaymentReceived>("orders/payment-received")
          .RegisterEvent<SystemShutdown>("system/shutdown")
          .UseProducer(p => p.UseInProcess())
          .UseConsumer(c => c.UseInProcess().MatchDynamic(FlowConstants.EventSubscriptions.Kind));

    schema.UseFlow()
          .UseStateMachine()
          .UseEvent()
          .MapHttp()
          .Use<OrderProcess>();
});
```

`UseEvent()` on the Flow builder installs `UseRepositorySubscriptions()`, `FlowEventCatchHandler`, `FlowEventHandler`, and `ProcessEventLifecycleObserver`. Keep one bus configuration if the host already enables it.

## Step 4: Start the process and complete review

```http
POST /v1/processes:start
Content-Type: application/json

{ "definition_name": "OrderProcess" }
```

Use the returned process ID in the next route; `p1` is the ID in `processes/p1`:

```http
POST /v1/processes/p1:complete
Content-Type: application/json

{}
```

The completion parks the token (for example, `processes/p1/tokens/t1`) at the gateway. Verify that the subscription repository holds:

- A message row with `Kind = "flow"`, `Element = "Catch_Await_Review_orders/payment-received"`, `Token = "processes/p1/tokens/t1"`, and `CorrelationFilter` containing `flow-process = "processes/p1"` and `flow-token = "processes/p1/tokens/t1"`.
- A signal row with `Kind = "flow"`, `Token = null`, and an empty `CorrelationFilter`.

Both rows commit atomically with the transition.

## Step 5: Publish a correlated message and verify the branch

In application code with an injected `IEventBus` and `CancellationToken ct`, supply both ordinal correlation keys (`FlowConstants.EventSubscriptions.ProcessKey` and `FlowConstants.EventSubscriptions.TokenKey`) so only the targeted live token advances:

```csharp
using System.Collections.Generic;
using Schemata.Flow.Skeleton;

await bus.PublishAsync(
    new PaymentReceived(),
    new Dictionary<string, string> {
        [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1",
        [FlowConstants.EventSubscriptions.TokenKey]   = "processes/p1/tokens/t1",
    },
    ct);
```

Read the transition history at `GET /v1/processes/p1/transitions`. The message catch routes to `Fulfilled`; the two subscriptions for this wait are removed. A missing key, mismatched token, wrong key casing, or duplicate publish after leaving the wait writes no additional transitions. Check the current token and subscription rows as well as the history: a guard that declines an event leaves the active wait and its index intact. An event that matched an obsolete projection also writes no transition, but that wait is already gone. See [Flow event integration](../documents/flow/event.md#floweventhandler-and-delivermatchedcatchrequest).

## Step 6: Publish a signal and verify the branch

Start and complete review on fresh instances, then publish the broadcast signal without message correlation keys:

```csharp
await bus.PublishAsync(new SystemShutdown(), ct);
```

Each matched target process receives one `DeliverMatchedCatchRequest` for the event. Read its transition history to verify the `Cancelled` branch. This is the **end event name**; the process itself completes normally.

## Common pitfalls

- **Forgetting `MatchDynamic(FlowConstants.EventSubscriptions.Kind)`.** Without selecting `"flow"` on the consumer scope, `EventConsumer` skips dynamic matching and never calls `FlowEventHandler`.
- **Omitting `flow-process` or `flow-token` on message publishes.** Message subscriptions require exact ordinal matches on both correlation keys; payload fields do not select a process or token.
- **Catch names must match the bus event names.** A CLR type registered under a different wire name does not match the subscription.
- **The first transition from review arms the catches.** Starting the process alone leaves the token on `Review`.

## See also

- [Flow event integration](../documents/flow/event.md)
- [Flow HTTP transport](../documents/flow/http.md)
- [Flow with timers](flow-with-timers.md)
