# Flow

Add an enrollment workflow to the Student app from [Getting started](getting-started.md). The process pauses for review, then checks the student's age to select the final outcome.

## Add the packages

```shell
dotnet add package --prerelease Schemata.Flow.Foundation
dotnet add package --prerelease Schemata.Flow.StateMachine
dotnet add package --prerelease Schemata.Flow.Http
```

Use the app's persistence provider to configure the [Flow rows](../documents/flow/runtime.md#persistence) and register resource naming before canonical-name derivation. The sample uses HTTP from the existing web host.

## Define the process

Create `EnrollmentProcess.cs` in the same namespace as `Student`. The base definition constructor materializes the element properties; the derived constructor connects them.

```csharp
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;

public sealed class EnrollmentProcess : ProcessDefinition
{
    public UserTask Review { get; } = null!;
    public EndEvent Approved { get; } = null!;
    public EndEvent Rejected { get; } = null!;

    public EnrollmentProcess()
    {
        this.Start().Go(Review);
        this.During(Review).Decide(
            this.When<Student>(student => student.Age >= 18).Go(Approved),
            this.Otherwise().Go(Rejected));
    }
}
```

`When<Student>` reads the source bound as `student`. The guard selects `Approved` for an adult; the default path ends at `Rejected`.

## Enable the engine and map HTTP

Add this registration to the application's existing `UseSchemata` configuration:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseFlow()
          .UseStateMachine()
          .MapHttp()
          .Use<EnrollmentProcess>();
});
```

`UseFlow()` installs the foundation. `UseStateMachine()` installs the single-token runtime selected by `Use<EnrollmentProcess>()`. The registry validates the graph and rejects definitions whose selected runtime is missing.

For a process requiring parallel branches, subprocesses, loops or compensation, consult the [BPMN feature matrix](../documents/flow/bpmn-engine.md#feature-matrix). To use that engine, add `Schemata.Flow.Bpmn`, import `Schemata.Flow.Bpmn.Extensions`, call `UseBpmn()`, and specify `Use<EnrollmentProcess>(engine: "bpmn")`. The engine extension installs the runtime; the definition registration selects it. A host can install both engines and choose per definition.

For gRPC clients, add `Schemata.Flow.Grpc` and use `MapGrpc()`. The [Flow gRPC reference](../documents/flow/grpc.md) lists the RPCs.

## Verify

Start the host:

```shell
dotnet run
```

Send a start request, replacing the source with the canonical `name` returned by the Student create endpoint:

```http
POST /v1/processes:start
Content-Type: application/json

{
  "definition_name": "EnrollmentProcess",
  "source": "students/a1b2c3d4e5f6a7b8",
  "display_name": "Student enrollment"
}
```

The start handler loads and binds the source, then returns the process at `Review`. Take the final segment of its canonical `name` (`p1` for `processes/p1`) and complete the activity:

```http
POST /v1/processes/p1:complete
Content-Type: application/json

{}
```

Read the snapshot or `GET /v1/processes/p1/transitions` to see whether the token reached `Approved` or `Rejected`. This process has one ready token. For a process with several ready tokens, send the intended token's canonical name in the `token` field.

## Next steps

- [Flow with events](../cookbook/flow-with-events.md): resume a process when a message or signal arrives.
- [Flow with timers](../cookbook/flow-with-timers.md): schedule a timer wake-up.

## See also

- [Flow DSL](../documents/flow/dsl.md)
- [Flow runtime and persistence](../documents/flow/runtime.md)
- [Flow HTTP transport](../documents/flow/http.md)
