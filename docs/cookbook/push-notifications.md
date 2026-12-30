# Push notifications

## What you'll build

Gate notification delivery during UTC quiet hours, route dynamic subscribers separately from fixed merchant endpoints, and schedule deferred delivery through the host scheduler. Immediate, queued, and scheduled sends share one `IPushService` facade and one `SendPushRequest` dispatch gate.

## Prerequisites

- Complete the [Push guide](../guides/push.md) to register the console transport, subscription repository, and resource naming advisor.

## Step 1: Filter delivery during quiet hours

Create `QuietHoursPushAdvisor.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;

public sealed class QuietHoursPushAdvisor(TimeProvider time) : IPushDeliveryAdvisor
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(AdviceContext context, PushDelivery delivery, CancellationToken ct = default) =>
        Task.FromResult(time.GetUtcNow().Hour is >= 22 or < 7 ? AdviseResult.Handle : AdviseResult.Continue);
}
```

Register it on the Push builder in Step 2. Each matching endpoint is marked `Skipped` from 22:00 through 06:59 UTC. Quiet hours are evaluated at execution time, so a submission may be accepted for scheduling and later skipped. The advisor does not reschedule it.

## Step 2: Enable host scheduling

Add `Schemata.Scheduling.Foundation` if it is not already present. Push uses the host `IScheduler` directly; no separate Push scheduling bridge package is needed:

```shell
dotnet add package --prerelease Schemata.Scheduling.Foundation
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

Use a fresh local database for `EnsureCreatedAsync()`. In `Program.cs`, outside `UseSchemata` and before `builder.Build()`, install the repository execution store if the app has not already selected one:

```csharp
builder.Services.AddSchemataSchedulingRepositoryStore();
```

Inside `UseSchemata`, activate the host scheduler alongside Push:

```csharp
schema.UseScheduling();
schema.UsePush()
      .AddTransport<ConsolePushTransport>("console")
      .AddDeliveryAdvisor<QuietHoursPushAdvisor>();
```

`UsePush()` automatically registers `PushDispatchJob` (`schemata.push.send`) into the scheduler's job registry when Scheduling is active.

## Step 3: Target dynamic subscribers vs. fixed merchants

Use `RecipientTarget` when delivery should expand all current subscriptions for a dynamic user at execution time. Use `FixedTarget` when delivery must stay pinned to one or more exact version-bound endpoints (for example, a merchant integration whose `BindingVersion` was captured when the event was produced):

```csharp
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;

public sealed class ScheduledNotificationService(IPushService push, TimeProvider time)
{
    public ValueTask<PushResult> NotifySubscriberLaterAsync(string userId, CancellationToken ct)
    {
        var notification = new PushNotification(
            Id: $"welcome-{userId}",
            Content: PushContent.FromBytes(
                PushConstants.Content.Text,
                PushConstants.MediaTypes.PlainText,
                Encoding.UTF8.GetBytes("Welcome later")),
            Target: new RecipientTarget($"users/{userId}"),
            Options: new PushOptions { TimeToLive = TimeSpan.FromMinutes(10) },
            Subject: $"users/{userId}");

        return push.ScheduleAsync(notification, time.GetUtcNow().AddSeconds(30), ct);
    }

    public ValueTask<PushResult> NotifyMerchantAsync(SubscriptionRef merchantEndpoint, CancellationToken ct)
    {
        var notification = new PushNotification(
            Id: $"settlement-{merchantEndpoint.Subscription}",
            Content: PushContent.FromBytes(
                PushConstants.Content.Text,
                PushConstants.MediaTypes.PlainText,
                Encoding.UTF8.GetBytes("Settlement ready")),
            Target: new FixedTarget([merchantEndpoint]),
            Options: new PushOptions { TimeToLive = TimeSpan.FromMinutes(10) });

        return push.EnqueueAsync(notification, ct);
    }
}
```

Register the service with `builder.Services.AddScoped<ScheduledNotificationService>()` or call `IPushService` directly from an application handler. When Scheduling is active, `EnqueueAsync` and `ScheduleAsync` return `PushAccepted` carrying the durable Scheduling `Operation`. At due time, `PushDispatchJob` executes `DeliverPushRequest`, resolves dynamic targets or verifies fixed endpoint versions, and records the serialized `PushReport` in execution output.

## Step 4: Verify the delivery and gate

Use the guide's development-only endpoint to create the `alice` subscription. To exercise deferred delivery, inject `ScheduledNotificationService notifications` and call `NotifySubscriberLaterAsync(userId, ct)`:

```csharp
var result = await notifications.NotifySubscriberLaterAsync(userId, ct);
return result switch
{
    PushExecuted executed => Results.Ok(new { kind = "executed", report = executed.Report }),
    PushAccepted accepted => Results.Ok(new { kind = "accepted", operation = accepted.Operation }),
    _ => throw new InvalidOperationException("Unexpected Push result."),
};
```

With Scheduling installed, the response includes the accepted operation. Use its canonical name with the [Scheduling operation surface](../documents/scheduling/persistence.md#schematajobexecution) if it is mapped, or read the operation through `IOperationService`. When it completes, inspect the `PushReport` in the operation response output. Outside quiet hours, the console transport accepts the notification. Inside quiet hours, inspect the `Skipped` target outcomes: the report is `AllFailed` when all matching targets were skipped. An immediate execution, including missing-scheduler fallback, contains the report at `report.summary`; an accepted scheduling response does not.

## Common pitfalls

- **Confusing an event topic with membership.** A recipient or fixed target can carry a `Topic` without requiring enrollment in that topic. Use `new TopicTarget("orders.paid")` when you want only bindings that explicitly subscribed to `orders.paid`. Use `new ChannelTarget("ops", Topic: "incident.opened")` to reach channel members with a separate business label.
- **Skipping host scheduler setup.** If `IScheduler` is not registered, `EnqueueAsync` and `ScheduleAsync` fall back to immediate delivery with `FallbackReason = "scheduler_unavailable"` and a `PushConstants.SchedulerUnavailable` warning log, including for future scheduled times. Always install `UseScheduling()` and an `IJobExecutionStore` when deferred execution is required.
- **Expecting job-level retries.** `PushDispatchJob` fails fast if a scheduling row retries at `Attempt > 1` so accepted endpoints are never re-sent. Push can schedule a separate execution for one pinned endpoint when `IPushRetryPolicy` approves a confirmed transient failure.
- **Confusing caller permission with a delivery filter.** A delivery advisor applies when a target is about to send. The [control plane](../documents/push/control-plane.md) checks configured caller permissions and the selected providers’ policies before submitting the notification.

## See also

- [Push guide](../guides/push.md)
- [Push dispatch](../documents/push/dispatch.md)
- [Subscriptions](../documents/push/subscriptions.md)
- [Scheduling persistence](../documents/scheduling/persistence.md)
