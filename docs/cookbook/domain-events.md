# Publish domain events after commit

## What you'll build

Publish a `StudentEnrolled` notification after the Student resource create commits. A rolled-back create sends no notification; a publish failure after commit cannot undo the Student write.

## Prerequisites

- The Student CRUD API, including its resource naming advisor, from [Getting started](../guides/getting-started.md).
- The `StudentEnrolled` event, handler, in-process event bus, and audit storage from the [Event bus guide](../guides/event-bus.md). Remove the temporary `/event-check` endpoint for this exercise.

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

Create a Student and inspect the handler log and audit table:

```http
POST /v1/students
Content-Type: application/json

{"full_name":"Alice","age":20}
```

Expect an enrollment log and a succeeded event audit row before the successful request returns. Send a create that is rejected before persistence and check that it produces no enrollment notification. A failure reported after commit may still leave the Student row present.

## Step 4: Enable buffered aggregate events (optional)

For a domain model that already implements `IHasPendingEvents`, add `Schemata.Entity.Event` and call `UseEvent()` on the `AddRepository<...>()` builder. The built-in committed advisor handles that buffer on resource mutations; do not also register this recipe's manual advisor for the same notification. `AggregateBase` from `Schemata.Domain.Skeleton` is an optional base that supplies buffering through `Raise(IEvent)` and `DequeuePendingEvents()`.

## Common pitfalls

- **Publishing from a pre-commit advisor.** A subscriber could act before the business write succeeds. Capture and enlist a callback instead.
- **Retrying the create when publication fails.** The business data can already be committed. Retry decisions must distinguish a failed commit from post-commit delivery failure.
- **Treating audit as an outbox.** Audit rows record observed activity. If eventual delivery is required across process or broker failure, implement a durable delivery mechanism and make handlers idempotent.

## See also

- [Event bus guide](../guides/event-bus.md)
- [Pending entity events](../documents/entity/pending-events.md)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md#delivery-and-transaction-boundaries)
