# Messaging

Send a query to one in-process handler and add logging around its execution. Start with the application host from [Getting started](getting-started.md), or add `Schemata.Messaging.Skeleton` to an existing host.

## Define a query

Add these types to your application. `IQuery<decimal>` opts the request into the ordinary wrap pipeline.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Messaging.Skeleton;

public sealed record PriceQuery(string Product) : IQuery<decimal>;

public sealed class PriceQueryHandler : IRequestHandler<PriceQuery, decimal>
{
    public Task<decimal> HandleAsync(PriceQuery request, AdviceContext context, CancellationToken ct = default)
        => Task.FromResult(9.99m);
}
```

## Register the handler

In `Program.cs`, before building the host:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;

// Add before builder.Build().
builder.Services.AddInProcessRequestDispatcher();
builder.Services.AddScoped<IRequestHandler<PriceQuery, decimal>, PriceQueryHandler>();
```

Register one handler for the exact request/response pair. Inject `IRequestDispatcher` into a scoped application service or endpoint; it uses the provider from which it was resolved.

## Add a wrap advisor

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Messaging.Skeleton.Advisors;

public sealed class LoggingPriceQueryAdvisor(ILogger<LoggingPriceQueryAdvisor> logger)
    : IRequestPipelineAdvisor<PriceQuery, decimal>
{
    public int Order => 0;

    public Task<decimal> AdviseAsync(
        AdviceContext context,
        PriceQuery request,
        RequestHandlerContinuation<decimal> next,
        CancellationToken ct = default)
    {
        logger.LogInformation("Dispatching {Product}", request.Product);
        return next(ct);
    }
}
```

Add the advisor to the same service collection before building the host:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Messaging.Skeleton.Advisors;

builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRequestPipelineAdvisor<PriceQuery, decimal>, LoggingPriceQueryAdvisor>());
```

The dispatcher sorts wraps by `Order`. A wrap can return a response without calling `next`. A plain `IRequest<TResponse>` does not run these unkeyed wraps; it still runs an explicitly installed keyed validation stage.

## Verify

From a call site with an injected `IRequestDispatcher dispatcher` and the caller's cancellation token `ct`, send a query:

```csharp
var price = await dispatcher.SendAsync<PriceQuery, decimal>(new PriceQuery("widget"), ct);
```

Expect `price` to be `9.99m` and an Information-level log containing `Dispatching widget` when that log level is enabled. If the dispatcher reports multiple handlers, remove the duplicate registration for this pair.

## Next steps

Use [scoped streams](../documents/messaging/streams.md) for a result that remains active across enumeration. For a command that crosses processes, use the [RabbitMQ request/reply recipe](../cookbook/rabbitmq-event-bus.md#step-6-perform-a-requestreply-call).

## See also

- [Messaging reference](../documents/messaging/overview.md)
- [Validation](../documents/validation.md)
- [Advice pipeline](../documents/core/advice-pipeline.md)
