# Event bus

Publish a typed event in process to a local static handler inside a restored message scope. Start with an ASP.NET Core host (for example, the [Student application](getting-started.md) or a minimal `UseSchemata` host).

## Add the package

```shell
dotnet add package --prerelease Schemata.Event.Foundation
```

## Define the event and handler

Add these types to the application:

```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Event.Skeleton;

public sealed record StudentEnrolled(string StudentName, int Age) : IEvent;

public sealed class StudentEnrolledHandler(ILogger<StudentEnrolledHandler> logger)
    : IEventHandler<StudentEnrolled>
{
    public Task HandleAsync(StudentEnrolled message, IReadOnlyList<EventSubscriptionMatch> matches,
        AdviceContext advice, CancellationToken ct = default)
    {
        logger.LogInformation("Student enrolled: {Name}, age {Age}", message.StudentName, message.Age);
        return Task.CompletedTask;
    }
}
```

## Configure the local static bus

Inside the `UseSchemata` callback, enable the in-process producer and register the handler:

```csharp
schema.UseEvent()
      .UseProducer(p => p.UseInProcess())
      .UseHandler<StudentEnrolled, StudentEnrolledHandler>();
```

Local static-only dispatch routes directly by the event object's runtime type inside a restored message scope, bypassing wire registration and persisted subscription tables.

## Verify

For a local check, add a temporary POST endpoint before `app.Run()`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Event.Skeleton;

app.MapPost("/event-check", async (HttpContext http) => {
    var bus = http.RequestServices.GetRequiredService<IEventBus>();
    await bus.PublishAsync(new StudentEnrolled("Alice", 20), http.RequestAborted);
    http.Response.StatusCode = StatusCodes.Status204NoContent;
});
```

Send `POST /event-check`. Expect the Information-level handler log for Alice before the `204 No Content` response returns. Remove the development endpoint after checking. This exercise publishes an in-process notification with no persistence side effects.

## Optional repository-backed subscriptions

To match stored subscriptions, register a stable wire name with
`RegisterEvent<StudentEnrolled>("students/student-enrolled")`, call `UseRepositorySubscriptions()` on the
`EventBuilder`, and opt the target scope into matching with `MatchDynamic(kind)`. Map
`Schemata.Event.Foundation.Entities.SchemataEventSubscription` with your repository provider and
supply an application add advisor that assigns each subscription's resource `Name`. A static
handler can ignore the `matches` argument; `advice.ServiceProvider` is the restored consumption scope.

## Next steps

Use the [domain events recipe](../cookbook/domain-events.md) to publish when a Student create commits. Use the [RabbitMQ recipe](../cookbook/rabbitmq-event-bus.md) when consumers need to run outside the producer process.

## See also

- [Event reference](../documents/event/overview.md)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md)
- [Event providers](../documents/event/providers.md)
