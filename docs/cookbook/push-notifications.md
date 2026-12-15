# Push notifications

## What you'll build

Gate notification delivery during UTC quiet hours, then persist a send for a later attempt. Both immediate and scheduled sends go through the same gate.

## Prerequisites

- Complete the [Push guide](../guides/push.md) to register the console transport, subscription repository, and resource naming advisor.

## Step 1: Gate dispatch with an advisor

Create `QuietHoursPushAdvisor.cs`:

```csharp
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;

public sealed class QuietHoursPushAdvisor(TimeProvider time)
    : IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>
{
    public int Order => 0;

    public Task<ImmutableArray<TransportResult>> AdviseAsync(
        AdviceContext ctx,
        SendPushRequest request,
        RequestHandlerContinuation<ImmutableArray<TransportResult>> next,
        CancellationToken ct = default)
    {
        return time.GetUtcNow().Hour is >= 22 or < 7
            ? Task.FromResult(ImmutableArray<TransportResult>.Empty)
            : next(ct);
    }
}
```

Inside the existing `schema.ConfigureServices` callback, register the closed advisor. In `Program.cs`, import `System.Collections.Immutable`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.DependencyInjection.Extensions`, `Schemata.Messaging.Skeleton.Advisors`, `Schemata.Push.Foundation.Commands`, and `Schemata.Push.Skeleton`.

```csharp
services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>,
    QuietHoursPushAdvisor>());
```

Schemata Core supplies the default `TimeProvider`. Between 22:00 and 07:00 UTC the advisor returns before the transport handler runs. This implements suppression, not rescheduling.

## Step 2: Enable scheduled dispatch

Add the bridge packages if they are not already present:

```shell
dotnet add package --prerelease Schemata.Scheduling.Foundation
dotnet add package --prerelease Schemata.Push.Scheduling
```

Import `Schemata.Scheduling.Skeleton.Entities` in `AppDbContext.cs` and `Program.cs`. For the guide's EF Core app, add these properties inside `AppDbContext`:

```csharp
public DbSet<SchemataJob> Jobs => Set<SchemataJob>();
public DbSet<SchemataJobExecution> JobExecutions => Set<SchemataJobExecution>();
```

Register both repositories and reuse the guide's application naming advisor in `schema.ConfigureServices`:

```csharp
services.AddRepository<SchemataJob, EfCoreRepository<AppDbContext, SchemataJob>>();
services.AddRepository<SchemataJobExecution, EfCoreRepository<AppDbContext, SchemataJobExecution>>();
services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
```

Use a fresh local database for `EnsureCreatedAsync()`, or apply a migration to the existing schema. In `Program.cs`, outside `UseSchemata` and before `builder.Build()`, install the repository execution store if the app has not already selected one:

```csharp
builder.Services.AddSchemataSchedulingRepositoryStore();
```

Inside `UseSchemata`, activate the host scheduler once. Add the Push bridge to the existing Push registration:

```csharp
schema.UseScheduling();
schema.UsePush().AddTransport<ConsolePushTransport>().UseScheduling();
```

The two `UseScheduling()` calls have different receivers: `schema` selects the scheduler's job and execution types, and `SchemataPushBuilder` adds the push job and `IScheduledPushService`. Both extensions are in `Microsoft.AspNetCore.Builder`.

## Step 3: Schedule a notification

Call the scheduled facade from trusted application code after recording the recipient's subscription. This service uses the same recipient address as the guide:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Resource;
using Schemata.Push.Scheduling;
using Schemata.Push.Skeleton;

public sealed class ScheduledNotificationService(IScheduledPushService push)
{
    public ValueTask<Operation> NotifyAsync(string userId, CancellationToken ct)
    {
        var message = new PushContext("Welcome later", new RecipientTarget($"users/{userId}"));
        return push.ScheduleSendAsync(message, DateTimeOffset.UtcNow.AddSeconds(30), ct);
    }
}
```

Register the service with `builder.Services.AddScoped<ScheduledNotificationService>()` or use the same call from an existing application handler. The returned operation describes the saved execution; its `CanonicalName` comes from the execution row. At the due time the job deserializes the request and dispatches the send.

## Step 4: Verify the delivery and gate

Use the guide's development-only endpoint to create the `alice` subscription. To exercise deferred delivery, replace the endpoint's `IPushService` dependency with `ScheduledNotificationService notifications`, and replace its send loop and final return with:

```csharp
var operation = await notifications.NotifyAsync(userId, ct);
return Results.Ok(operation);
```

Call the development endpoint again. Check that it returns an operation immediately with a stored `operations/...` canonical name. Outside quiet hours, look for `Welcome later` after the due time and inspect the execution output for the `console` transport's `Sent` result. During quiet hours, the execution can still succeed; the advisor's empty transport result list shows that fan-out did not run. Use the [Scheduling operation surface](../documents/scheduling/persistence.md#schematajobexecution) only if separately exposed, or inspect the repository row.

## Common pitfalls

- **Skipping storage configuration.** Register the scheduler's execution store, repository, and naming advisor before scheduling. The Push bridge adds the job type, not those dependencies.
- **Expecting automatic redelivery.** Successful execution means the push job returned normally. A `Failed` transport result or an empty outcome list is not retried by the bridge.
- **Confusing permission with dispatch policy.** An advisor on `SendPushRequest` gates delivery even for scheduled or internal sends. The separately mapped [control plane](../documents/push/control-plane.md) has its own caller permissions.

## See also

- [Push guide](../guides/push.md)
- [Push dispatch](../documents/push/dispatch.md)
- [Subscriptions](../documents/push/subscriptions.md)
- [Scheduling persistence](../documents/scheduling/persistence.md)
