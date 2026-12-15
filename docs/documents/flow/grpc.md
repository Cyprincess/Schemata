# Flow gRPC transport

`Schemata.Flow.Grpc` exposes process execution over gRPC. Its `MapGrpc()` extension activates `SchemataFlowGrpcFeature`; the feature's dependencies provide shared Resource gRPC transport behavior. Process verbs enter the dispatcher in `ResourceMethodRequest` envelopes, enabling wrap-position authentication and coarse authorization.

## Where the code lives

| Package                    | Key files                                                                                                                                                                                                                                                                                        |
| -------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Schemata.Flow.Grpc` | `Features/SchemataFlowGrpcFeature.cs`, `Services/ProcessDefinitionService.cs`, `FlowServiceMethodProvider.cs`, `FlowGrpcMethods.cs`, `Extensions/ServiceCollectionExtensions.cs` |
| `Schemata.Flow.Foundation` | `StartProcessHandler.cs`, `FlowStartProcessHandler.cs`, `CompleteActivityHandler.cs`, `CorrelateMessageHandler.cs`, `ThrowSignalHandler.cs`, `TerminateProcessHandler.cs`, `CancelTokenHandler.cs`, `FlowResourceRegistration.cs`, `FlowRunner.cs`, `ProcessRegistry.cs`, `Commands/ListProcessDefinitionsQuery.cs`, `Handlers/DefaultListProcessDefinitionsHandler.cs` |
| `Schemata.Flow.Skeleton`   | `Models/StartProcessInstanceRequest.cs`, `Models/CompleteActivityRequest.cs`, `Models/CorrelateMessageRequest.cs`, `Models/ThrowSignalRequest.cs`, `Entities/SchemataProcess.cs`, `Entities/SchemataProcessToken.cs`, `Entities/SchemataProcessTransition.cs`, `Models/ProcessDefinitionInfo.cs` |

## Activation

`MapGrpc()` chains off the `SchemataFlowBuilder` that `UseFlow` returns:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseFlow()
          .UseStateMachine()
          .MapGrpc()
          .Use<OrderProcess>();
});
```

`SchemataFlowGrpcFeature` declares `[DependsOn<SchemataFlowFeature>]` and
`[DependsOn<SchemataGrpcResourceFeature>]`. The Resource feature supplies the generated resource
RPCs, and the shared gRPC transport supplies exception mapping and server reflection.

## Feature registration

`SchemataFlowGrpcFeature.ConfigureServices`:

1. Registers the host's process, token, and transition types on the gRPC transport with
   the same operation and custom method sets as the HTTP feature.
2. Registers `ProcessDefinitionService` as scoped and adds its `FlowServiceMethodProvider`.

`ConfigureEndpoints` maps the definitions service via `endpoints.MapGrpcService<ProcessDefinitionService>()`.

`FlowResourceRegistration.RegisterHandlers` registers `FlowSourceLoader`, `FlowStartProcessHandler`,
`CompleteActivityHandler`, `CorrelateMessageHandler`, `ThrowSignalHandler`,
`TerminateProcessHandler`, and `CancelTokenHandler`. The same Foundation type also holds the typed
operation and `ResourceMethodAttribute` facts consumed by both transport features, so gRPC and HTTP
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


## Service synthesis

The Resource gRPC transport synthesizes one `ResourceService<,,,>` per registered resource. The
service name comes from `GrpcResourceNaming.ServiceName` and the singular read off the resource's
`[CanonicalName]` leaf placeholder: `SchemataProcess` (`processes/{process}`) becomes
`ProcessService`, `SchemataProcessToken` (`processes/{process}/tokens/{token}`) becomes
`TokenService`, and `SchemataProcessTransition` (`processes/{process}/transitions/{transition}`)
becomes `TransitionService`. The
synthesized services are mapped via `endpoints.MapGrpcService`; the same
`ResourceOperationHandler` runs under both HTTP and gRPC.

### Read RPCs

`Get` and `List` come from the resource registration, producing the standard read RPCs on each
service:

| Service             | List RPC          | Get RPC         |
| ------------------- | ----------------- | --------------- |
| `ProcessService`    | `ListProcesses`   | `GetProcess`    |
| `TokenService`      | `ListTokens`      | `GetToken`      |
| `TransitionService` | `ListTransitions` | `GetTransition` |

## Routing and method mapping

The Resource gRPC transport synthesizes one RPC per custom method on the parent service. Schemata
names each RPC `{PascalVerb}{Singular}` from the resource descriptor:

| RPC | Flow command |
| --- | --- |
| `StartProcess` | `StartProcessRequest` |
| `CompleteProcess` | `CompleteActivityRequest` |
| `CorrelateProcess` | `CorrelateMessageRequest` |
| `SignalProcess` | `ThrowSignalRequest` |
| `TerminateProcess` | `TerminateProcessRequest` |

`start` and `signal` are collection-scoped on `ProcessService`; `complete`, `correlate`, and
`terminate` are instance-scoped on `ProcessService`.

### Token RPCs

| RPC | Flow command |
| --- | --- |
| `CancelToken` | `CancelTokenRequest` |

`cancel` is instance-scoped on `TokenService`.

Each handler implements `IRequestHandler<TRequest,TResponse>` for the dedicated wire request shared with HTTP. `ResourceMethodOperationHandler` constructs the method envelope with the gRPC principal and target, then dispatches it. The Flow handler processes the inner request after Resource handler stages complete.

`FlowStartProcessHandler` delegates source loading to `FlowSourceLoader`: the loader resolves the
optional `Source` canonical name through `IResourceTypeResolver`, checks the resolved type against
`IProcessRegistry.SourceTypes`, loads the entity through the registered `IRepository<TSource>`,
and constructs the `StartProcessRequest` command. When `Source` is empty, the handler dispatches
a start command without a source binding.

### Definitions service

`ProcessDefinitionService.ListProcessDefinitionsAsync` handles the
`schemata.flow.v1.ProcessDefinitionService/ListProcessDefinitions` unary RPC.

`ListProcessDefinitionsRequest` has optional protobuf fields `definition_name` (1) and
`definition_version` (2), and implements `ILinkRequest`. The service dispatches the same
`ListProcessDefinitionsQuery` used by HTTP. Its Foundation handler applies ordinal name/version
filters; omitting both fields returns all registered versions. Each entry has a canonical name
`definitions/{name}/versions/{version}`, labels, and the same definition graph as HTTP.

`FlowServiceMethodProvider` binds the concrete server method with the `FlowGrpcMethods` method
definition and protobuf-net marshallers.

Process responses project a `related` definitions link to the full
`/schemata.flow.v1.ProcessDefinitionService/ListProcessDefinitions` RPC with `definition_name`
and `definition_version` input attributes. Replaying those attributes returns the same filtered
rows as HTTP navigation. `FlowGrpcLinkTargetResolver` obtains the method from registered endpoint
metadata, so an unpublished RPC has no link. Token/transition `process` references and links use
the full canonical process name; spawner/token associations use their canonical token names.
Definition GET, catch, and parent/child process-operation links are not emitted. These trailers
are Schemata's gRPC link projection, rather than an HTTP linking standard for gRPC.

## Request and response wire format

`FlowGrpcMethods` configures the definitions request and result on its own protobuf-net model.
The Resource model covers the generated process, token, and transition services. Wire names
follow `ResourceWireNameRules` (`Name` dropped, `CanonicalName` → `name`) and then
`Humanizer.Underscore()` (snake_case). Custom-method request bodies ride the same wire shape as
the HTTP JSON: `StartProcessInstanceRequest` (`DefinitionName` / `DefinitionVersion` / `DisplayName` / `Description` /
`Source` / `IdempotencyKey` plus `ICanonicalName` and `IRequestIdentification`), `CompleteActivityRequest` (`Token`
plus `ICanonicalName`), `CorrelateMessageRequest` (`MessageName` / `Payload` / `Token` plus
`ICanonicalName`), and `ThrowSignalRequest` (`SignalName`, `Payload`, `Token`, canonical name,
and request identification).

The Resource model marshals scalar-keyed maps as protobuf map entries. A null string value is
written with the key only; a proto3 consumer sees the default empty string for that entry.
This wire behavior is independent of the syntax selected for reflected descriptors.

## Error mapping

`ExceptionMappingInterceptor` (registered by `SchemataTransportGrpcFeature`) wraps every flow RPC.
A `SchemataException` becomes a `Google.Rpc.Status` mapped through `RpcStatusBuilder.MapFromCanonical`
(all canonical codes map to their gRPC equivalents; unrecognized codes fall back to `Internal`).
Mapped details ride the `grpc-status-details-bin` trailer as `google.protobuf.Any` values.

## Reflection and metadata

Server reflection v1 and v1alpha include the mapped Flow resource RPCs and the definitions RPC.
`src/Schemata.Transport.Grpc/Proto/GrpcSchema.cs` calls protobuf-net `GetSchema` with proto2 syntax
and the mapped method definitions, then publishes the parsed descriptors. The definition and
Resource marshallers use their configured runtime models; the descriptor syntax does not change
the message bytes.

## Transport requirements

The HTTP and gRPC adapters share dispatch behavior, but publish their own bindings.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-136](https://google.aip.dev/136): POST and colon suffix for mutations | Enforced: Flow methods use POST with their registered colon verbs. | Not applicable: the native RPC path has no HTTP route suffix. |
| AIP-136: verb followed by noun | Not applicable: the HTTP suffix names the verb. | Enforced: generated Flow mutation RPCs use verb plus resource singular. |
| AIP-136: a single instance `name` variable; [AIP-127](https://google.aip.dev/127): full-name binding | Partial: the route reconstructs the canonical name from leaf and parent segments rather than binding one full resource-name variable. | Not applicable: requests carry resource names in message fields. |
| AIP-127: `google.api.http` method annotations | Not implemented: HTTP routes are mapped independently. | Not implemented: reflected descriptors do not declare those HTTP bindings. |
| [AIP-193](https://google.aip.dev/193): canonical errors and details | Partial: the shared error adapter handles dispatched failures; MVC binding errors can originate before that adapter. | Partial: mapped exceptions carry `google.rpc.Status` with supported details; existing `RpcException` values pass through and do not receive guaranteed details. |

## Extension points

- Add `[ResourceMethod]` advisors or replace a handler to change a verb's behavior; the methods ride
  the same Resource advisor pipeline as any custom method.
- Replace the `ListProcessDefinitionsQuery` handler to customize the definitions returned by the service.

## Caveats

- Process execution is resource-driven, not service-driven. The only hand-written gRPC service is the
  definitions lister; the verb and read RPCs are synthesized by the Resource transport.

## See also

- [Overview](overview.md)
- [Runtime Services](runtime.md)
- [HTTP Transport](http.md)
- [Custom Methods](../resource/custom-methods.md)
