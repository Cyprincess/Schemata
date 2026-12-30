# RabbitMQ event bus

## What you'll build

Move the Student event notification from in-process delivery to RabbitMQ with an explicit consumer queue and event allowlist. Verify confirmed publication, consumer delivery, and dead-letter routing via a broker policy, then optionally send a separate request/reply call through the same broker connection.

## Prerequisites

- A running RabbitMQ instance. The sample uses the connection defaults for a local broker.
- The [Event bus guide](../guides/event-bus.md) app, including the test publisher and static `StudentEnrolledHandler`.
- The `Schemata.Event.RabbitMq` package. The optional request/reply step also needs `Schemata.Dispatch.RabbitMq`.

## Step 1: Configure the producer and consumer

Replace the guide's event builder chain inside the existing `UseSchemata` callback. Declare a non-empty `QueueName` and exact `EventNames` allowlist for each consumer group.

```csharp
using Microsoft.AspNetCore.Builder;

schema.UseEvent()
      .RegisterEvent<StudentEnrolled>("students/student-enrolled")
      .UseProducer(p => p.UseRabbitMq())
      .UseConsumer(c => c.UseRabbitMq(options => {
          options.QueueName = "student-events";
          options.EventNames.Add("students/student-enrolled");
      }))
      .UseHandler<StudentEnrolled, StudentEnrolledHandler>();
```

This exercise places both sides in one host. For separate hosts, keep the same exchange and `RegisterEvent` wire-name mapping, declare the consumer queue and `EventNames` allowlist on the receiving host, and register its handlers there. Static handlers do not require a subscription repository.

For stored subscriptions, use Foundation’s `.UseRepositorySubscriptions()`, configure the `SchemataEventSubscription` repository, and opt the target scope into the kinds it handles with `c.MatchDynamic(...)`.

## Step 2: Configure dead-lettering as a broker policy

The consumer declares durable, non-exclusive, non-auto-deleted queues without hard-coded `x-dead-letter-exchange` arguments. Configure dead-lettering in RabbitMQ with a [dead-letter policy](https://www.rabbitmq.com/docs/dlx#how-dead-lettering-is-configured) targeting `student-events` (for example, pointing to `schemata.events.dlx`), and bind an inspection queue to `schemata.events.dlx` with key `#` if you want to inspect rejected deliveries.

## Step 3: Publish from the development endpoint

Keep the guide's `POST /event-check` endpoint. In this recipe, return `StatusCodes.Status202Accepted` after awaiting `PublishAsync`. It completes after publisher confirmation, `OnDeliveredAsync` observers, and publication scope cleanup. The consumer settles the delivery independently.

If publication fails after submission, `EventBus` throws `EventPublishException` with a classified `Status`:

- `Unroutable`: mandatory routing returned the message because no queue matched the routing key.
- `BrokerRejected`: the broker negatively acknowledged the publish.
- `Unknown`: transport failure or cancellation left the broker outcome indeterminate.
- `Confirmed`: the broker confirmed the publish, but channel cleanup, `OnDeliveredAsync` observation, or publication scope disposal failed afterwards.

## Step 4: Verify broker delivery

Start the host and check that `student-events` is bound to `schemata.events` with exact key `students/student-enrolled` before sending `POST /event-check`. Expect `202 Accepted` and, separately, the handler's enrollment log. A fast consumer can leave the queue empty by the time you inspect it.

## Step 5: Verify dead-letter routing

Publish a message to `schemata.events` on the bound routing key `students/student-enrolled` with an invalid payload or missing `message_id`. The consumer validates the wire contract, `MessageId`, metadata, and JSON payload before checking the group's `EventNames` allowlist, rejects invalid deliveries without requeueing (`BasicNackAsync(..., requeue: false)`), and relies on your broker policy to route dead letters. In contrast, a registered, valid event outside the group's `EventNames` allowlist is observed as `Ignored` and acknowledged without invoking handlers, advisors, or dynamic subscription sources.

## Step 6: Perform a request/reply call

This step is optional. Selecting `Event.RabbitMq` alone leaves public `IRequestDispatcher` requests on the local dispatcher. To send public requests over RabbitMQ as well, define a plain request and handler and register the RabbitMQ request dispatcher in `ConfigureServices`. Each request type sent through `IRequestDispatcher` needs a wire-name binding; absent bindings fail even when a local handler exists.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;

public sealed record BrokerPriceQuery(string ProductId) : IRequest<decimal>;

public sealed class BrokerPriceHandler : IRequestHandler<BrokerPriceQuery, decimal>
{
    public Task<decimal> HandleAsync(BrokerPriceQuery request, AdviceContext context, CancellationToken ct = default)
        => Task.FromResult(9.99m);
}
```

```csharp
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;

// Inside the ConfigureServices callback.
services.AddDataProtection().SetApplicationName("pricing");
services.AddScoped<IRequestHandler<BrokerPriceQuery, decimal>, BrokerPriceHandler>();
services.AddRequestContract<BrokerPriceQuery, decimal>("pricing.quote");
services.AddRabbitMqRequestDispatcher(options => {
    options.ServiceName = "pricing-service";
    options.QueueName   = "pricing";
});
```

The event provider already registers the shared RabbitMQ connection provider. Event publishing, event consumption, and request/reply own separate channels. A host using only request/reply calls `services.AddRabbitMqTransport()` and, for production deployments, registers a TLS-configured `IRabbitMqConnectionProvider` plus a shared Data Protection key ring (see the [two-host Dispatch guide](../guides/dispatch.md#dispatch-across-hosts-with-rabbitmq-optional)). Replies travel over RabbitMQ Direct Reply-To (`amq.rabbitmq.reply-to`) with a correlation ID inside Data Protection envelopes rather than an event registration. The request consumer restores message context, runs the local request pipeline, disposes the execution scope, and publishes the protected reply before acknowledging the request. The default reply timeout is 30 seconds.

Add the following development endpoint before `app.Run()`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;

app.MapGet("/price/{productId}", async (string productId, HttpContext http) => {
    var dispatcher = http.RequestServices.GetRequiredService<IRequestDispatcher>();
    return await dispatcher.SendAsync<BrokerPriceQuery, decimal>(
        new BrokerPriceQuery(productId), http.RequestAborted);
});
```

After the `pricing` queue is bound, expect `GET /price/widget-1` to return the JSON number `9.99`. To observe consumer rejection in development, send an unprotected frame to `schemata.requests` with the bound routing key `pricing.quote`. The worker rejects it without requeueing. A frame on an unbound key does not reach that consumer. Remove both development endpoints when finished.

## Common pitfalls

- **Omitting `QueueName` or `EventNames`.** Consumer registration validates both immediately. Topic exchanges reject wildcard segments (`*` and `#`) so every binding is an exact stable event name.
- **Leaving the local producer registered.** Replace `UseProducer(p => p.UseInProcess())` rather than adding a second producer. The first `IEventTransport` registration owns the slot.
- **Treating confirmation as processing.** A confirmed publish or `EventPublishStatus.Confirmed` exception means the broker accepted the message; consumers still settle independently, and unacknowledged deliveries may be redelivered after a channel drop. Make handlers idempotent where redelivery is possible.
- **Sharing wire registries by accident.** Event and request wire names are separate. Register each request type and response pair independently; the reply is matched by correlation ID.

## See also

- [Event providers](../documents/event/providers.md#rabbitmq-provider)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md)
- [Dispatch request/reply](../documents/dispatch/overview.md#rabbitmq)
