# Event bus

Publish a typed event in process and observe its handler and audit row. Start with the EF Core [Student application](getting-started.md).

## Add the package

```shell
dotnet add package --prerelease Schemata.Event.Foundation
```

## Define the event and handler

Add these types to the application:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Schemata.Event.Skeleton;

public sealed record StudentEnrolled(string StudentName, int Age) : IEvent;

public sealed class StudentEnrolledHandler(ILogger<StudentEnrolledHandler> logger)
    : IEventHandler<StudentEnrolled>
{
    public Task HandleAsync(StudentEnrolled message, CancellationToken ct = default)
    {
        logger.LogInformation("Student enrolled: {Name}, age {Age}", message.StudentName, message.Age);
        return Task.CompletedTask;
    }
}
```

## Prepare audit storage

Add these sets to the existing `AppDbContext`:

```csharp
using Microsoft.EntityFrameworkCore;
using Schemata.Event.Skeleton.Entities;

// Inside AppDbContext.
public DbSet<SchemataEvent> Events => Set<SchemataEvent>();
public DbSet<SchemataEventSubscription> EventSubscriptions => Set<SchemataEventSubscription>();
```

Update the database schema. In the local SQLite exercise, use a new database with the guide's `EnsureCreatedAsync` step or apply a migration to your existing database. The subscription table can remain empty for in-process dispatch, but it must exist.

Add an advisor to name new audit rows independently of the event wire name:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Skeleton.Entities;

public sealed class EventAuditNameAdvisor : IRepositoryAddAdvisor<SchemataEvent>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext context,
        IRepository<SchemataEvent> repository,
        SchemataEvent entity,
        MutationOptions options,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entity.Name))
        {
            entity.Name = Guid.NewGuid().ToString("N");
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

## Configure the in-process bus

Inside the existing `UseSchemata` callback, register the event and its persistence:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Skeleton.Entities;

schema.UseEvent()
      .RegisterEvent<StudentEnrolled>("students/student-enrolled")
      .UseProducer(p => p.UseInProcess())
      .UseHandler<StudentEnrolled, StudentEnrolledHandler>();

schema.ConfigureServices(services => {
    services.AddRepository<SchemataEvent, EfCoreRepository<AppDbContext, SchemataEvent>>();
    services.AddRepository<SchemataEventSubscription, EfCoreRepository<AppDbContext, SchemataEventSubscription>>();
    services.TryAddEnumerable(ServiceDescriptor.Scoped<
        IRepositoryAddAdvisor<SchemataEvent>, EventAuditNameAdvisor>());
});
```

The in-process producer also registers the local dispatch context. The handler is scoped and the wire name stays stable if the CLR type's name changes.

## Verify

For a local check, add a temporary POST endpoint before `app.Run()`, after database initialization:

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

Send `POST /event-check`. Expect the Information-level handler log for Alice before the response and an audit row with `EventType = "students/student-enrolled"` and `State = Succeeded`. Remove the development endpoint after checking. This exercise publishes a notification only; it does not create a Student row.

## Next steps

Use the [domain events recipe](../cookbook/domain-events.md) to publish when a Student create commits. Use the [RabbitMQ recipe](../cookbook/rabbitmq-event-bus.md) when consumers need to run outside the producer process.

## See also

- [Event reference](../documents/event/overview.md)
- [Event dispatch pipeline](../documents/event/dispatch-pipeline.md)
