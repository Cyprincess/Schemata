# Dispatch

Send a query to one in-process handler and add logging around its execution. Start with the application host from [Getting started](getting-started.md), or add `Schemata.Dispatch` to an existing host.

## Define a query

Add these types to your application. `IQuery<decimal>` opts the request into the ordinary wrap pipeline.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;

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
using Schemata.Dispatch;

// Add before builder.Build().
builder.Services.AddDispatch();
builder.Services.AddScoped<IRequestHandler<PriceQuery, decimal>, PriceQueryHandler>();
```

Register one handler for the exact request/response pair. Inject `IRequestDispatcher` into a scoped application service or endpoint; it uses the provider from which it was resolved.

## Add a wrap advisor

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.Advisors;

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
using Schemata.Dispatch.Advisors;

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

## Dispatch across hosts with RabbitMQ (optional)

Move `PriceQuery` across process boundaries by adding `Schemata.Dispatch.RabbitMq` and `Schemata.Transport.RabbitMq` to both hosts, plus `RabbitMQ.Client` where the connection provider is defined. Both hosts share the `PriceQuery` type, the `"pricing.v1.price"` contract name, the same `ServiceName`, and a shared ASP.NET Core Data Protection key ring.

### Supply a TLS connection provider

The built-in `RabbitMqConnectionProvider` sets host, port, credentials, virtual host, timeouts, heartbeat, and network recovery interval only from `RabbitMqConnectionOptions` and leaves TLS unconfigured. Register a custom `IRabbitMqConnectionProvider` whose `ConnectionFactory` enables TLS with certificate validation and loads broker credentials from configuration or a secret store managed by the deployer:

```csharp
using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;
using Schemata.Transport.RabbitMq;

public sealed class TlsRabbitMqConnectionProvider(IConfiguration configuration)
    : IRabbitMqConnectionProvider, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection?           _connection;

    public async ValueTask<IConnection> GetConnectionAsync(CancellationToken ct = default) {
        if (_connection is { IsOpen: true } open) {
            return open;
        }

        await _gate.WaitAsync(ct);
        try {
            if (_connection is { IsOpen: true } current) {
                return current;
            }

            var host = configuration["RabbitMq:Host"]
                ?? throw new InvalidOperationException("RabbitMq:Host is required.");
            var factory = new ConnectionFactory {
                HostName    = host,
                Port        = configuration.GetValue("RabbitMq:Port", 5671),
                VirtualHost = configuration["RabbitMq:VirtualHost"] ?? "/",
                UserName    = configuration["RabbitMq:UserName"]
                    ?? throw new InvalidOperationException("RabbitMq:UserName is required."),
                Password    = configuration["RabbitMq:Password"]
                    ?? throw new InvalidOperationException("RabbitMq:Password is required."),
                Ssl = new SslOption {
                    Enabled                = true,
                    ServerName             = configuration["RabbitMq:TlsServerName"] ?? host,
                    Version                = SslProtocols.None,
                    AcceptablePolicyErrors = SslPolicyErrors.None,
                },
            };

            _connection = await factory.CreateConnectionAsync(ct);
            return _connection;
        } finally {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync() {
        if (_connection is { } connection) {
            _connection = null;
            await connection.DisposeAsync();
        }

        _gate.Dispose();
    }
}
```

### Register shared services on both hosts

In each host's `Program.cs`, register one connection provider and the closed request contract. Use `AddRabbitMqTransport()` only when the host has not already installed the shared transport, for instance through the RabbitMQ Event provider. If the host already registered its connection provider, reuse that registration.

```csharp
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;
using Schemata.Transport.RabbitMq;

// Persist and protect keys in a shared store configured by the deployer.
builder.Services.AddDataProtection()
    .SetApplicationName("pricing");

builder.Services.AddSingleton<IRabbitMqConnectionProvider, TlsRabbitMqConnectionProvider>();
builder.Services.AddRabbitMqTransport();
builder.Services.AddRequestContract<PriceQuery, decimal>("pricing.v1.price");
```

### Configure the sender host

Leave `QueueName` empty for a sender-only host. Its session declares the request exchange when it first sends.

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddRabbitMqRequestDispatcher(options => {
    options.ServiceName = "pricing-service";
});
```

### Configure the worker host

Use the same Data Protection application name and persistent key ring as the sender. Register the handler and advisor, then configure the worker to declare the exchange and own the `pricing-workers` queue. `ConsumerContracts` binds that queue to `pricing.v1.price`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;

builder.Services.AddScoped<IRequestHandler<PriceQuery, decimal>, PriceQueryHandler>();
builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRequestPipelineAdvisor<PriceQuery, decimal>, LoggingPriceQueryAdvisor>());
builder.Services.AddRabbitMqRequestDispatcher(options => {
    options.ServiceName = "pricing-service";
    options.QueueName   = "pricing-workers";
    options.ConsumerContracts.Add("pricing.v1.price");
});
```

`AddRabbitMqRequestDispatcher` selects RabbitMQ whether it is registered before or after business services, while an explicit application registration of `IRequestDispatcher` keeps precedence. Use separate least-privilege broker accounts for senders and workers, and handle `RequestDispatchException` according to `Outcome` (`DispatchOutcome.NotSent` versus `DispatchOutcome.Unknown` for lost replies or indeterminate transport failures where application-owned reconciliation applies).

### Verify across hosts

Start the worker host first so `pricing-workers` binds to `schemata.requests` with routing key `pricing.v1.price`, then invoke `dispatcher.SendAsync<PriceQuery, decimal>(new PriceQuery("widget"), ct)` from the sender host. Expect `9.99m` on the sender host and `Dispatching widget` in the worker host's logs.

## Next steps

Use [scoped streams](../documents/dispatch/streams.md) for a result that remains active across enumeration. Combine broker event publishing with request/reply in the [RabbitMQ event bus recipe](../cookbook/rabbitmq-event-bus.md#step-6-perform-a-requestreply-call).

## See also

- [Dispatch reference](../documents/dispatch/overview.md)
- [Validation](../documents/validation.md)
- [Advice pipeline](../documents/core/advice-pipeline.md)
