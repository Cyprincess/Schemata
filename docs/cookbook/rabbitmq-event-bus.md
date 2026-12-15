# RabbitMQ event bus

## What you'll build

Move the Student event notification from in-process delivery to RabbitMQ. Verify an event and a dead letter, then optionally send a separate request/reply call through the same broker connection.

## Prerequisites

- A running RabbitMQ instance. The sample uses the connection defaults for a local broker.
- The [Event bus guide](../guides/event-bus.md) app, including the test publisher, handler, registered repositories and audit name advisor.
- The `Schemata.Event.RabbitMq` package. The optional request/reply step also needs `Schemata.Messaging.RabbitMq`.

## Step 1: Configure the producer and consumer

Replace the guide's event builder chain inside the existing `UseSchemata` callback. Keep its persistence registrations.

```csharp
using Microsoft.AspNetCore.Builder;

schema.UseEvent()
      .RegisterEvent<StudentEnrolled>("students/student-enrolled")
      .UseProducer(p => p.UseRabbitMq())
      .UseConsumer(c => c.UseInProcess().UseRabbitMq(options => {
          options.QueueName = "student-events";
          options.DeadLetterExchange = "schemata.events.dlx";
      }))
      .UseHandler<StudentEnrolled, StudentEnrolledHandler>();
```

This exercise places both sides in one host. For separate hosts, keep the same exchange and wire-name mapping, register the handler on the consumer, and configure its repositories. The receiver's `UseInProcess()` installs its local dispatch context; it does not register a competing producer.

## Step 2: Seed the subscription

After the schema is initialized and before `app.Run()`, seed a row that matches the event wire name. `UseHandler` does not create this row.

```csharp
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Event.Skeleton.Entities;

await using (var scope = app.Services.CreateAsyncScope())
{
    var subscriptions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
    var existing = await subscriptions.FirstOrDefaultAsync(
        q => q.Where(row => row.SubscriptionId == "demo.student-enrolled"));
    if (existing is null)
    {
        await subscriptions.AddAsync(new SchemataEventSubscription {
            Name = "student-enrolled",
            EventType = "students/student-enrolled",
            SubscriptionId = "demo.student-enrolled",
            Target = "student-log",
        });
        await subscriptions.CommitAsync();
    }
}
```

## Step 3: Publish from the development endpoint

Keep the guide's `POST /event-check` endpoint. In this recipe, set its status to `StatusCodes.Status202Accepted` after awaiting `PublishAsync`. It returns after publisher confirmation and producer-side observers, while the consumer can finish separately.

## Step 4: Verify broker delivery

Start the consumer and check that `student-events` is bound to the `schemata.events` exchange before sending `POST /event-check`. Expect `202 Accepted` and, separately, the handler's enrollment log. The producer audit row can appear as `Recorded` before the same host's consumer updates it to `Succeeded`. A fast consumer can leave the queue empty by the time you inspect it.

## Step 5: Verify dead-letter routing

In the broker UI, declare a development inspection queue and bind it to `schemata.events.dlx` with key `#`. The Schemata consumer declares the exchange but not this inspection queue. Publish a message to `schemata.events` with an unregistered routing key, such as `unknown/type`. Expect a warning from the consumer and a delivery to the inspection queue. In contrast, a registered event with no matching subscription is acknowledged and dropped.

## Step 6: Perform a request/reply call

This step is optional. Define a plain request and its handler. Then register the RabbitMQ dispatcher in the existing `ConfigureServices` callback so it fills the public dispatcher slots before capability defaults. Use a host where those slots are intended to send over the broker; unrelated local request contracts would otherwise need routing too.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Messaging.Skeleton;

public sealed record BrokerPriceQuery(string ProductId) : IRequest<decimal>;

public sealed class BrokerPriceHandler : IRequestHandler<BrokerPriceQuery, decimal>
{
    public Task<decimal> HandleAsync(BrokerPriceQuery request, AdviceContext context, CancellationToken ct = default)
        => Task.FromResult(9.99m);
}
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;

// Inside the ConfigureServices callback.
services.AddScoped<IRequestHandler<BrokerPriceQuery, decimal>, BrokerPriceHandler>();
services.AddRabbitMqRequestDispatcher(options => {
    options.QueueName = "pricing";
    options.Register<BrokerPriceQuery, decimal>("pricing.quote");
});
```

The event provider already registers the shared RabbitMQ connection. A host using only request/reply must also call `services.AddRabbitMqTransport()`. Reply routing uses one transport-owned exclusive reply queue and a correlation ID, not an event registration. The request consumer restores message context, runs the local request pipeline, and publishes the reply. The default reply timeout is 30 seconds.

Add the following development endpoint before `app.Run()`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;

app.MapGet("/price/{productId}", async (string productId, HttpContext http) => {
    var dispatcher = http.RequestServices.GetRequiredService<IRequestDispatcher>();
    return await dispatcher.SendAsync<BrokerPriceQuery, decimal>(
        new BrokerPriceQuery(productId), http.RequestAborted);
});
```

After the `pricing` queue is bound, expect `GET /price/widget-1` to return the JSON number `9.99`. Remove both development endpoints when finished.

## Common pitfalls

- **Leaving the local producer registered.** Replace `UseProducer(p => p.UseInProcess())` rather than adding a second producer. The first `IEventBus` provider registration owns the slot.
- **Expecting a topology update to rewrite an existing queue.** Pick a new queue name for an incompatible declaration, or migrate the old queue deliberately after draining or preserving its contents.
- **Treating confirmation as processing.** An accepted publish may be dropped for lack of a matching subscription or rejected by a handler. The bus has no transactional outbox or automatic producer retry.
- **Sharing wire registries by accident.** Event and request wire names are separate. Register each request type and response pair independently; the reply is matched by correlation ID.

## See also

- [Event providers](../documents/event/providers.md#rabbitmq-provider)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md)
- [Messaging request/reply](../documents/messaging/overview.md#rabbitmq)
