# Flow HTTP transport

`Schemata.Flow.Http` exposes process execution over HTTP. Its `MapHttp()` extension activates `SchemataFlowHttpFeature`; the feature's dependencies provide the shared Resource HTTP transport. Process verbs use `ResourceMethodRequest` envelopes, so dispatcher-wrap authentication and coarse authorization run before their Resource handler stages.

## Where the code lives

| Package                    | Key files                                                                                                                                                                                                                                                                                        |
| -------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Schemata.Flow.Http`       | `Features/SchemataFlowHttpFeature.cs`, `Controllers/ProcessDefinitionsController.cs`, `Extensions/SchemataBuilderExtensions.cs`                                                                                                                                                                |
| `Schemata.Flow.Foundation` | `StartProcessHandler.cs`, `FlowStartProcessHandler.cs`, `CompleteActivityHandler.cs`, `CorrelateMessageHandler.cs`, `ThrowSignalHandler.cs`, `TerminateProcessHandler.cs`, `CancelTokenHandler.cs`, `FlowResourceRegistration.cs`, `FlowRunner.cs`, `ProcessRegistry.cs`, `Commands/ListProcessDefinitionsQuery.cs`, `Handlers/DefaultListProcessDefinitionsHandler.cs` |
| `Schemata.Flow.Skeleton`   | `Models/StartProcessInstanceRequest.cs`, `Models/CompleteActivityRequest.cs`, `Models/CorrelateMessageRequest.cs`, `Models/ThrowSignalRequest.cs`, `Entities/SchemataProcess.cs`, `Entities/SchemataProcessToken.cs`, `Entities/SchemataProcessTransition.cs`, `Models/ProcessDefinitionInfo.cs` |

## Activation

`MapHttp()` chains off the `SchemataFlowBuilder` that `UseFlow` returns:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseFlow()
          .UseStateMachine()
          .MapHttp()
          .Use<OrderProcess>();
});
```

`SchemataFlowHttpFeature` declares `[DependsOn<SchemataFlowFeature>]` and
`[DependsOn<SchemataHttpResourceFeature>]`. The Resource feature provides the HTTP endpoints and
wire traits. Select and install the Flow engine independently of `MapHttp()`.

## Feature registration

`SchemataFlowHttpFeature.ConfigureServices`:

1. Adds the assembly containing the feature as an MVC `ApplicationPart` (via
   `AddSchemataApplicationPart<SchemataFlowHttpFeature>()`) so `ProcessDefinitionsController` is
   discovered. This bypasses the blanket `Schemata.*` assembly-part stripping.
2. Registers seven scoped services.
3. Registers three resources (`SchemataProcess`, `SchemataProcessToken`, `SchemataProcessTransition`)
   on the HTTP endpoint.

`FlowResourceRegistration.RegisterHandlers` registers `FlowSourceLoader`, `FlowStartProcessHandler`,
`CompleteActivityHandler`, `CorrelateMessageHandler`, `ThrowSignalHandler`,
`TerminateProcessHandler`, and `CancelTokenHandler`. The same Foundation type also holds the typed
operation and `ResourceMethodAttribute` facts consumed by both transport features, so HTTP and gRPC
use an identical handler set without a reflection-based `RegisterMethods` path.

`SchemataProcess` carries `Operations.Get`, `Operations.List`, and five custom methods:

```csharp
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Flow.Foundation;

resource.Operations = [Operations.Get, Operations.List];
resource.Methods = [
    new("start",     typeof(FlowStartProcessHandler), ResourceMethodScope.Collection),
    new("complete",  typeof(CompleteActivityHandler)),
    new("correlate", typeof(CorrelateMessageHandler)),
    new("signal",    typeof(ThrowSignalHandler), ResourceMethodScope.Collection),
    new("terminate", typeof(TerminateProcessHandler)),
];
```

`SchemataProcessToken` carries `Operations.Get`, `Operations.List`, and the `cancel` custom method. `SchemataProcessTransition` is registered read-only (`Get`, `List`).


## Routing and method mapping

### Process operations

Collection-scoped verbs bind to the collection; instance-scoped verbs bind to `{name}`.
Each `{name}` segment is a resource ID, not a URL-encoded canonical name. The controller
constructs the canonical name from the route values. See [transport requirements](grpc.md#transport-requirements)
for the distinction from AIP resource-name bindings.

| Method | HTTP | Flow command |
| --- | --- | --- |
| `start` | `POST ~/v1/processes:start` | `StartProcessRequest` |
| `complete` | `POST ~/v1/processes/{name}:complete` | `CompleteActivityRequest` |
| `correlate` | `POST ~/v1/processes/{name}:correlate` | `CorrelateMessageRequest` |
| `signal` | `POST ~/v1/processes:signal` | `ThrowSignalRequest` |
| `terminate` | `POST ~/v1/processes/{name}:terminate` | `TerminateProcessRequest` |

Each handler implements `IRequestHandler<TRequest,TResponse>` for its dedicated wire request. `ResourceMethodOperationHandler` constructs the method envelope with the route target and `HttpContext.User`, then sends it through `IRequestDispatcher`. The Flow handler translates the inner request into the runner command.

`FlowStartProcessHandler` delegates source loading to `FlowSourceLoader`: the loader resolves the
optional `Source` canonical name through `IResourceTypeResolver`, checks the resolved type against
`IProcessRegistry.SourceTypes`, loads the entity through the registered `IRepository<TSource>`,
and constructs the `StartProcessRequest` command. When `Source` is empty, the handler dispatches
a start command without a source binding.

### Token operations

| Method | HTTP | Flow command |
| --- | --- | --- |
| `cancel` | `POST ~/v1/processes/{name}/tokens/{token}:cancel` | `CancelTokenRequest` |

`CancelTokenHandler` accepts `CancelTokenResourceRequest`, whose canonical name comes from the
route, and returns the post-cancel snapshot.

### Read operations

The `Get` and `List` operations come from the resource registration, not a hand-written controller:

| HTTP                                                 | Action                         |
| ---------------------------------------------------- | ------------------------------ |
| `GET ~/v1/processes`                                 | List process instances         |
| `GET ~/v1/processes/{name}`                          | Get one instance               |
| `GET ~/v1/processes/{name}/tokens`                   | List an instance's tokens      |
| `GET ~/v1/processes/{name}/tokens/{token}`           | Get one token                  |
| `GET ~/v1/processes/{name}/transitions`              | List an instance's transitions |
| `GET ~/v1/processes/{name}/transitions/{transition}` | Get one transition             |

### Definitions endpoint

`ProcessDefinitionsController` is the only hand-written controller. Mounted at
`~/v1/processes:definitions`, its single `GET` binds optional `definitionName` and
`definitionVersion` query fields to `ListProcessDefinitionsQuery`. The Foundation handler
filters registration names and versions using ordinal comparisons; omitting both returns all
registrations. Each row carries `CanonicalName`, the four `IDescriptive` label fields,
`messages` (declared message names with their labels), and the definition graph:

- `elements` — `name`, shape `kind`, `scope` (enclosing sub-process, absent at the top level),
  event `position`, `trigger` and `trigger_kind` (the event definition's name and shape),
  `attached_to`, `interrupting`, `is_terminate`, `triggered_by_event`, `loop`, plus label fields.
- `flows` — `source` / `target` element names, `is_default`, `is_conditional`, plus label fields.
  The guard expression itself never crosses the wire.

Together the fields carry enough structure to rebuild the BPMN diagram from one list call.
The gRPC path exposes the same rows.

Process responses expose a `related` definitions link with the process's `definitionName` and
`definitionVersion` query inputs. Following it replays the same filtered list. Token and
transition `process` fields contain the full canonical owner name, and association links target
that name directly. Token spawner and transition token links also use canonical names.
`Flow.Foundation/Linking/FlowLinkContributor.cs` owns these relations; HTTP projects them only
when the destination operation is registered. Standard child, self, and pagination links remain
owned by the Resource link semantics. Definition GET, catch, and parent/child process-operation
links are not emitted.

### Which messages a token accepts

The server does not project this. A client derives it from the definition graph it already
holds: look up the element named by the token's `state_name` / `waiting_at_name`, and when its
`kind` is `EventBasedGateway` follow `flows` from that name to the targets whose `position` is
`IntermediateCatch` and whose `trigger_kind` is `Message`, collecting their `trigger`; a token
waiting directly on such a catch accepts that one message. The graph says nothing about
authorization — intersect it with your own permission model.

## Request and response wire format

The Resource HTTP transport's `SchemataJsonTraits` applies to the flow resources: `Name` is
dropped, `CanonicalName` serializes as `name`, snake_case is applied to remaining properties.
Custom-method requests live in `Schemata.Flow.Skeleton.Models`:

```csharp
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

public sealed class StartProcessInstanceRequest : ICanonicalName, IRequestIdentification
{
    public string  DefinitionName { get; set; } = null!;
    public string  DefinitionVersion { get; set; } = "1";
    public string? DisplayName    { get; set; }
    public string? Description    { get; set; }
    public string? Source         { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Name           { get; set; }   // ICanonicalName
    public string? CanonicalName  { get; set; }   // ICanonicalName
    public string? RequestId      { get; set; }   // IRequestIdentification
}

public sealed class CompleteActivityRequest : ICanonicalName
{
    public string? Token         { get; set; }
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
}

public sealed class CorrelateMessageRequest : ICanonicalName
{
    public string  MessageName   { get; set; } = null!;
    public string? Payload       { get; set; }
    public string? Token         { get; set; }
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
}

public sealed class ThrowSignalRequest : ICanonicalName, IRequestIdentification
{
    public string  SignalName    { get; set; } = null!;
    public string? Payload       { get; set; }
    public string? Token         { get; set; }
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? RequestId     { get; set; }
}
```

`Source` is a canonical name bound to the started process. `Payload` carries the message or signal
body as JSON. Flow binds it to the declaration of each selected catch in its process's pinned
definition. The HTTP `:signal` endpoint returns an empty resource response after the broadcast.
The [Flow runner and its dispatch command](runtime.md) return per-process results, including payload
failures. These results are not included in the HTTP response.
`:terminate` and `:cancel` take no body.

## Error mapping

The Resource HTTP transport's `UseExceptionHandler` covers every flow endpoint. Runtime errors
map through the [shared HTTP error adapter](../resource/http-transport.md#error-mapping):
`NotFoundException` for missing instances, definitions,
or tokens; `FailedPreconditionException` for state-machine violations; `InvalidArgumentException`
for malformed or incompatible payloads in addressed operations; and `Internal` for unmapped
exceptions.

## Reflection and metadata

The MVC route table is the HTTP surface description. `ProcessDefinitionsController` provides a
runtime catalog of registered process definitions; there is no separate reflection endpoint.

## Extension points

- Register a closed `IRequestPipelineAdvisor<...>` for envelope-wide Flow method behavior, or use Resource method-stage advisors for behavior requiring the loaded target.
- `[Anonymous]` on the resource operation bypasses authentication and coarse authorization for that operation. Entitlement filtering remains active.

## Caveats

- Process execution is resource-driven, not controller-driven. The only controller is the
  definitions lister; the verbs and read endpoints are synthesized by the Resource transport.
- The definition graph describes the declared process. Boundary and event-sub-process
  subscriptions armed while a token is active are visible as elements but are not implied by the
  token's current wait.
- Response links cover the process, its definition, tokens, and transitions. A catch link is
  deferred until a catch resource endpoint exists: catches are graph elements, and the framework
  serves no catch resource to link to.

## See also

- [Overview](overview.md)
- [Runtime Services](runtime.md)
- [gRPC Transport](grpc.md)
- [Custom Methods](../resource/custom-methods.md)
