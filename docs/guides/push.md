# Push

Add a console notification transport to the Student app from [Getting Started](getting-started.md). You will store a recipient's subscription, send a message, and inspect the delivery outcome locally.

## Add the package

From the Student app directory:

```shell
dotnet add package --prerelease Schemata.Push.Foundation
```

## Configure subscription storage

Add this property inside `AppDbContext` so the existing EF Core setup includes the subscription table:

```csharp
public DbSet<SchemataPushSubscription> PushSubscriptions => Set<SchemataPushSubscription>();
```

Import `Schemata.Push.Skeleton.Entities` at the top of `AppDbContext.cs` and `Program.cs`. In the `schema.ConfigureServices` callback in `Program.cs`, add the closed repository and the application's naming advisor:

```csharp
services.AddRepository<SchemataPushSubscription, EfCoreRepository<AppDbContext, SchemataPushSubscription>>();
services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddResourceName<SchemataPushSubscription>>());
```

Create `AdviceAddResourceName.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class AdviceAddResourceName<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class, ICanonicalName
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx,
        IRepository<TEntity> repository,
        TEntity entity,
        MutationOptions options,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entity.Name))
        {
            entity.Name = Guid.NewGuid().ToString("N");
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

The advisor sets the resource's short name so the repository can derive `pushSubscriptions/{push_subscription}`. It does not change the recipient's owner address. For the guide's `EnsureCreatedAsync()` setup, point the app at a fresh local SQLite file so both tables are created.

## Implement a transport

Push resolves recipient subscriptions in the registered repository before it calls the transport.

Create `ConsolePushTransport.cs`:

```csharp
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;

public sealed class ConsolePushTransport(ISubscriptionTargets subscriptions, TimeProvider time) : IPushTransport
{
    public async ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default)
    {
        var delivery = attempt.Delivery;
        if (delivery.Content.Contract != PushConstants.Content.Text)
        {
            return new PushNotSent(TransportStatus.Rejected, "unsupported_content");
        }

        var status = await subscriptions.CheckAsync(delivery.Endpoint, delivery.Audience, ct);
        ct.ThrowIfCancellationRequested();
        if (status is { } unavailable)
        {
            return new PushNotSent(unavailable, "subscription_ineligible");
        }
        if (delivery.RemainingAt(time.GetUtcNow()) <= TimeSpan.Zero)
        {
            return new PushNotSent(TransportStatus.Expired, "ttl_elapsed");
        }

        var text = Encoding.UTF8.GetString(delivery.Content.Bytes.Span);
        Console.WriteLine($"[console:{delivery.Endpoint.Reference}] {text}");
        return new TransportResult(TransportStatus.Accepted);
    }
}
```

The transport checks the exact binding and its original audience, then checks the remaining lifetime after that read.

## Enable push

In the `UseSchemata` callback in `Program.cs`, register Push and the scoped transport:

```csharp
schema.UsePush()
      .AddTransport<ConsolePushTransport>("console");
```

`UsePush()` installs the local subscription and delivery services. For browser delivery, use the optional [Web Push transport](../documents/push/dispatch.md#web-push-delivery). Remote management is a separate [control surface](../documents/push/control-plane.md); map and secure it only if clients need it.

## Verify

Add `using System.Text;`, `using Microsoft.AspNetCore.Http;`, and `using Schemata.Push.Skeleton;` at the top of `Program.cs`. Add this temporary development-only endpoint after `builder.Build()` and before `app.Run()`:

```csharp
if (app.Environment.EnvironmentName == "Development")
{
    app.MapPost("/demo/notify/{userId}", async (
        string userId,
        IPushSubscriptionManager subscriptions,
        IPushService push,
        CancellationToken ct) =>
    {
        var owner = $"users/{userId}";
        var subscription = await subscriptions.AddAsync(owner, "console", "desk-1", ct: ct);
        if (subscription is null)
        {
            return Results.Problem("The subscription write was not applied.", statusCode: 409);
        }

        var notification = new PushNotification(
            Id: $"welcome-{userId}",
            Content: PushContent.FromBytes(
                PushConstants.Content.Text,
                PushConstants.MediaTypes.PlainText,
                Encoding.UTF8.GetBytes("Welcome, Alice")),
            Target: new RecipientTarget(owner),
            Options: new PushOptions());

        var result = await push.SendAsync(notification, ct);
        if (result is not PushExecuted executed)
        {
            return Results.Problem("Expected immediate execution.", statusCode: 500);
        }

        foreach (var outcome in executed.Report.Outcomes)
        {
            Console.WriteLine($"{outcome.Endpoint.Provider} ({outcome.Endpoint.Reference}): {outcome.Result.Status}");
        }

        return Results.Ok(new { report = executed.Report });
    });
}
```

Run the app in Development on loopback:

```shell
dotnet run --no-launch-profile -- --environment Development --urls http://localhost:5000
```

```shell
curl -X POST http://localhost:5000/demo/notify/alice
```

Look for `[console:pushSubscriptions/{generated-name}]` in the console, a JSON response whose `report.summary` is `all-accepted`, and one outcome entry with `status` equal to `accepted`. A second call reuses the live subscription with the same binding version and performs a new send. The demonstration endpoint calls trusted application services directly; remove it before deploying.

## Next steps

- [Push notifications](../cookbook/push-notifications.md): gate a send and defer delivery through Scheduling.
- [Control plane](../documents/push/control-plane.md): expose authenticated subscription management to clients.

## See also

- [Push overview](../documents/push/overview.md)
- [Subscriptions](../documents/push/subscriptions.md)
- [Dispatch and Web Push delivery](../documents/push/dispatch.md)
