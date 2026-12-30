# Flow with timers

## What you'll build

Start an approval process, complete its review to arm a timer, and verify that the scheduled firing reaches an end event.

## Prerequisites

- The host, repository mappings, and consumer name generation from the [Flow guide](../guides/flow.md) and [Scheduling guide](../guides/scheduling.md).
- `Schemata.Flow.Scheduling` and `Schemata.Flow.Http`.
- An execution store and repositories for Flow, jobs, and executions that can join the same unit of work.

## Step 1: Model a timer wait

```csharp
using System;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;

public sealed class ApprovalProcess : ProcessDefinition
{
    public UserTask Review { get; } = null!;
    public EndEvent Approved { get; } = null!;

    public ApprovalProcess()
    {
        this.Start().Go(Review);
        this.During(Review).Await(
            this.OnTimer(TimeSpan.FromSeconds(5)).Go(Approved));
    }
}
```

`.Await(...)` places the duration catch behind an event-based gateway. The process starts on `Review`; completing that activity puts the token at the gateway and arms the timer. The timer branch leads directly to `Approved`.

## Step 2: Enable the timer bridge

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Flow.StateMachine.Extensions;

builder.Services.AddSchemataSchedulingRepositoryStore();

builder.UseSchemata(schema => {
    schema.UseScheduling();
    schema.UseFlow()
          .UseStateMachine()
          .UseScheduling()
          .MapHttp()
          .Use<ApprovalProcess>();
});
```

The schema-level call installs the scheduler; the Flow-builder call installs timer catch arming and registers the timer job. `MapHttp()` publishes the process methods used below. If the host already installs the repository store, keep its existing registration.

## Step 3: Start the process and arm the timer

```http
POST /v1/processes:start
Content-Type: application/json

{ "definition_name": "ApprovalProcess" }
```

Use the process ID from the returned canonical `name` in the next route. The example uses `p1` for a returned name of `processes/p1`:

```http
POST /v1/processes/p1:complete
Content-Type: application/json

{}
```

Look for the timer's schedule slot in `SchemataJob.Key`, not `Name`. Its form is `flow-{processLeaf}-{elementName}-{tokenLeaf}`; `Subject` is the process canonical name. The job and its pending execution are written in the Flow transition's unit of work.

## Step 4: Verify the firing

After the due time, read the process and its tokens:

```http
GET /v1/processes/p1
```

The process reaches `Completed` and the token clears `WaitingAtName`. To inspect the wait before it fires, use a longer duration and check the token list; `WaitingAtName` identifies the gateway rather than the timer branch. Timer delivery sends `RunEventRequest` for the live registration and addressed token without a caller principal.

## Common pitfalls

- **A start is not a completion.** The timer is armed only after `:complete` moves the token from `Review` to the event-based gateway.
- **The timer belongs to the Flow transition.** The [schedule transaction participant](../documents/flow/scheduling.md#catch-arming) keeps the timer and Flow state in the same commit.
- **Only a current scheduled occurrence can resume a timer.** Manual `:run` has no occurrence and the timer job rejects it with `FLOW_TIMER_STALE_FIRING`. See [timer firing](../documents/flow/scheduling.md#timer-firing).
- **A duration is not a cron expression.** `OnTimer(TimeSpan)` creates a relative duration; see [schedule conversion](../documents/flow/scheduling.md#schedule-conversion) for date and cycle definitions.

## See also

- [Flow scheduling integration](../documents/flow/scheduling.md)
- [Flow with events](flow-with-events.md)
- [Cron jobs](cron-jobs.md)
