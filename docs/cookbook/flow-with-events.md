# Flow with events

## What you'll build

Complete an order review to arm a message and a signal catch. Publish one event to demonstrate message delivery, then use a separate instance to verify the signal branch.

## Prerequisites

- The host, repository mappings, and consumer name generation from the [Flow guide](../guides/flow.md).
- The in-process setup from the [Event Bus guide](../guides/event-bus.md), including a repository for `SchemataEventSubscription` that can join the Flow unit of work.
- `Schemata.Flow.Event` and `Schemata.Flow.Http`.

## Step 1: Define the event types

```csharp
using Schemata.Event.Skeleton;

public sealed class PaymentReceived : IEvent;
public sealed class SystemShutdown : IEvent;
```

The process catch defines whether the bus event is delivered as a message or signal. The CLR type identifies the event to the bus.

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

`.Await(...)` creates an event-based gateway with one intermediate catch per branch. Set the catch names to the same names used by the event registry; subscription lookup compares the dispatched wire name against the stored catch `EventType`.

## Step 3: Register the process and bus routing

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseEvent()
          .RegisterEvent<PaymentReceived>("orders/payment-received")
          .RegisterEvent<SystemShutdown>("system/shutdown")
          .UseProducer(p => p.UseInProcess())
          .UseConsumer(c => c.UseInProcess());

    schema.UseFlow()
          .UseStateMachine()
          .UseEvent()
          .MapHttp()
          .Use<OrderProcess>();
});
```

The Flow-builder `UseEvent()` registers catch arming and an event handler. Keep one bus configuration if the host already enables it.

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

The completion parks the token at the gateway. Verify that the subscription repository holds a message row addressed to the token and a signal row addressed to the process. Both rows commit with the transition.

## Step 5: Publish a message and verify the branch

In application code with an injected `IEventBus` and a `CancellationToken ct`, publish while only the example instance is waiting for payment:

```csharp
await bus.PublishAsync(new PaymentReceived(), ct);
```

Read the transition history at `GET /v1/processes/p1/transitions`. The message catch routes to `Fulfilled`; the two subscriptions for this wait are removed. Message delivery addresses the token named on each matching subscription. The built-in bridge does not select a single order from the payload, so use a direct process `:correlate` call when your caller needs to target one known process among multiple matching waits.

## Step 6: Publish a signal and verify the branch

Start and complete review on fresh instances, then publish through the same bus:

```csharp
await bus.PublishAsync(new SystemShutdown(), ct);
```

Each matched target process receives one signal delivery for the event. Read its transition history to verify the `Cancelled` branch. This is the **end event name**; the process itself completes normally.

## Common pitfalls

- **Catch names must match the bus event names.** A CLR type registered under a different wire name does not match the subscription.
- **Fields on the event are payload, not routing metadata.** The bus checks `EventType` and any configured `CorrelationFilter`; it does not match payload fields or use `CorrelationKey` to select subscriptions.
- **The first transition from review arms the catches.** Starting the process alone leaves the token on `Review`.

## See also

- [Flow event integration](../documents/flow/event.md)
- [Flow HTTP transport](../documents/flow/http.md)
- [Flow with timers](flow-with-timers.md)
