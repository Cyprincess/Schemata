# Publish domain events after commit

## What you'll build

Publish a `StudentEnrolled` notification after the Student resource create commits. A rolled-back create sends no notification; a publish failure after commit cannot undo the Student write.

## Prerequisites

- The Student CRUD API, including its resource naming advisor, from [Getting started](../guides/getting-started.md).
- The `StudentEnrolled` event, handler, and local static in-process event bus from the [Event bus guide](../guides/event-bus.md). Remove the temporary `/event-check` endpoint for this exercise.

## Step 1: Prepare a post-commit callback

Add a committed advisor. `Prepare` captures the data it needs without publishing; it returns a callback for creates only.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Skeleton;

public sealed class PublishStudentEnrolledAdvisor(IEventBus bus)
    : IResourceMutationCommittedAdvisor<Student>
{
    public int Order => 0;

    public Func<CancellationToken, Task>? Prepare(Student student, Operations operation)
    {
        if (operation is not Operations.Create)
        {
            return null;
        }

        var message = new StudentEnrolled(student.FullName ?? string.Empty, student.Age);
        return ct => bus.PublishAsync(message, ct);
    }
}
```

## Step 2: Register the advisor

Add the advisor to the existing `ConfigureServices` callback. It shares the operation's lifetime; the bus is scoped.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.Repository.Advisors;

services.TryAddEnumerable(ServiceDescriptor.Scoped<
    IResourceMutationCommittedAdvisor<Student>, PublishStudentEnrolledAdvisor>());
```

The resource mutation stages the write, then prepares and enlists the callback. The unit of work invokes that callback after the durable write. With the in-process provider, the callback awaits handler completion.

## Step 3: Verify through the create endpoint

Create a Student and inspect the handler log:

```http
POST /v1/students
Content-Type: application/json

{"full_name":"Alice","age":20}
```

Expect an enrollment log before the successful request returns. Send a create that is rejected before persistence (or rolled back) and check that it writes no row and produces no enrollment notification. If publication throws after the database transaction commits, the error propagates to the caller while the committed Student row remains durable.

## Step 4: Enable buffered aggregate events (optional)

For a domain model that already implements `IHasPendingEvents`, add `Schemata.Entity.Event` and call `UseEvent()` on the `AddRepository<...>()` builder. The built-in `AdviceCommittedPendingEvents` advisor publishes that buffer on committed resource mutations. Use it instead of this recipe's manual advisor for the same notification. `AggregateBase` from `Schemata.Domain.Skeleton` is an optional base that supplies buffering through `Raise(IEvent)` and `DequeuePendingEvents()`.

## Common pitfalls

- **Publishing from a pre-commit advisor.** A subscriber could act before the business write succeeds. Capture and enlist a callback instead.
- **Retrying the create when publication fails.** The business data can already be committed. Retry decisions must distinguish a failed commit from post-commit delivery failure.
- **Assuming commit guarantees delivery.** A process can stop after the Student write commits and before the notification reaches a handler or broker. If eventual delivery is required, implement durable application-owned recovery. See [pending event caveats](../documents/entity/pending-events.md#caveats).

## See also

- [Event bus guide](../guides/event-bus.md)
- [Pending entity events](../documents/entity/pending-events.md)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md#delivery-and-transaction-boundaries)
