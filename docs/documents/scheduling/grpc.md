# Scheduling gRPC transport

The Scheduling gRPC transport exposes `SchemataJob` and `SchemataJobExecution` as resources. `MapGrpc()` is the concrete Scheduling extension that activates `SchemataSchedulingGrpcFeature`; its dependencies supply Resource gRPC behavior. Resource and method requests enter dispatcher wraps, including enabled authentication and coarse authorization, before Scheduling handler stages.

## Where the code lives

| Package                        | Key files                                                                                                                                                                                                      |
| ------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Grpc`     | `Features/SchemataSchedulingGrpcFeature.cs`, `Extensions/SchemataBuilderExtensions.cs`                                                                                                                         |
| `Schemata.Scheduling.Foundation` | `RunJobHandler.cs`, `CancelOperationHandler.cs`, `WaitOperationHandler.cs`                                                                                                                                     |
| `Schemata.Scheduling.Skeleton`   | `RunJobRequest.cs`, `WaitOperationRequest.cs`, `OperationMapper.cs`, `Entities/SchemataJob.cs`, `Entities/SchemataJobExecution.cs`                                                                             |

## Activation

```csharp
schema.UseScheduling()
      .MapGrpc()
      .WithJob<HelloJob>("*/5 * * * *");
```

`MapGrpc()` activates `SchemataSchedulingGrpcFeature` and returns the same `SchedulingBuilder`. The feature depends on Scheduling and Resource gRPC features; those dependencies provide scheduling runtime and shared gRPC transport behavior.

## Feature registration

`SchemataSchedulingGrpcFeature.ConfigureServices` performs two steps:

1. Registers the three custom-method handlers as scoped services — `RunJobHandler<TJob, TExecution>`,
   `CancelOperationHandler`, `WaitOperationHandler` — plus the mapper that projects
   `SchemataJobExecution` to Scheduling's `Operation` DTO (`OperationMapper.FromExecution`).
2. Registers two resources tagged with `GrpcResourceAttribute.Name`:
   - `SchemataJob` (entity = request = detail = summary), with the `Run` custom method on
     `RunJobHandler<TJob, TExecution>`, which executes `TriggerJobRequest<TExecution>` directly
     through `IRequestExecutor` in the current `AdviceContext`.
   - `SchemataJobExecution` projected through the `Operation` DTO (request = detail = summary =
     `Operation`), with `Operations = [Get, List, Delete]` and the `Cancel` / `Wait` custom
     methods (`CancelOperationHandler` passes the current `AdviceContext` to
     `IOperationService.CancelAsync`).

The resource registrations route through `SchemataResourceFeature`, so all service synthesis and
method binding happen in the Resource gRPC pipeline.

## Service synthesis

`SchemataJob` carries `[CanonicalName("jobs/{job}")]`, so the Resource gRPC transport synthesizes a
`JobService` with the standard `ListJobs`, `GetJob`, `CreateJob`, `UpdateJob`, `DeleteJob` RPCs.
`SchemataJobExecution` carries `[CanonicalName("operations/{operation}")]` and is projected through
`Operation`, producing an `OperationService` with `ListOperations`, `GetOperation`,
`DeleteOperation`. With
`[ResourcePackage]` set, the prefix `{package}.` precedes each service name.

The closed `ResourceService<,,,>` implementations are mapped via `endpoints.MapGrpcService`. The
same `ResourceOperationHandler` runs under both HTTP and gRPC, so advisors and validation behave
identically across transports.

## Routing and method mapping

The Resource gRPC transport names custom-method RPCs `{PascalVerb}{Singular}` from the resource
descriptor.

| Service            | RPC                                                             | Handler                  |
| ------------------ | --------------------------------------------------------------- | ------------------------ |
| `JobService`       | `ListJobs` / `GetJob` / `CreateJob` / `UpdateJob` / `DeleteJob` | synthesized              |
| `JobService`       | `RunJob`                                                        | `RunJobHandler`          |
| `OperationService` | `ListOperations` / `GetOperation` / `DeleteOperation`           | synthesized              |
| `OperationService` | `CancelOperation`                                               | `CancelOperationHandler` |
| `OperationService` | `WaitOperation`                                                 | `WaitOperationHandler`   |

`Operations` on the execution resource is set to `[Get, List, Delete]`; `Create` and `Update` are
not exposed. `RunJob` returns a Schemata `Operation` for the persisted submission. Clients can
poll `GetOperation`, call unary `WaitOperation`, or request cancellation through `CancelOperation`.
These RPCs belong to the synthesized resource service shown above.

## Request and response wire format

`SchemataProtoModelConfigurator` (in the resource gRPC transport) adds each request, detail,
summary, and `ListResultBase<TEntity, TSummary>` to the shared `RuntimeTypeModel`. Wire names follow the
same `ResourceWireNameRules` aliases as HTTP (`Name` dropped, `CanonicalName` → `name`,
`EntityTag` → `etag`, `Entities` → plural), then go through snake_case via Humanizer
`Underscore()`. Payloads serialize with the same field names as the HTTP JSON. Scalar-keyed
`Dictionary<string, string?>` values are marshalled as protobuf map entries. A null string value
is written with the key only; a proto3 consumer sees the default empty string for that entry.

Custom-method request bodies are the same types as the HTTP transport:
`RunJobRequest`, `CancelOperationRequest`, and `WaitOperationRequest`. Each implements
`IRequestPrincipal`; the resource method pipeline binds the gRPC call's `HttpContext.User` before
dispatch.

`RunJob` uses the stored job variables and overlays the request's variables for this occurrence.

### Related resource metadata

Scheduling.Foundation supplies the same domain relations to the gRPC link projector. Each projected target contains the full RPC path. For the default execution resource, a job's `executions` relation targets `/Schemata.Scheduling.Skeleton.Entities.OperationService/ListOperations` with a `filter` attribute equal to `job="jobs/example"`. An execution's `job` relation targets `/Schemata.Scheduling.Skeleton.Entities.JobService/GetJob` with `name="jobs/example"`. The resource package, or its CLR namespace when no package is declared, qualifies the service name; host-selected job and execution entity types determine the registered RPCs.

The `subject` relation carries the referenced resource's full Get RPC and its canonical `name` input. It is emitted only for an explicitly supplied Subject resolving to a registered addressable resource with an enabled gRPC Get operation. Null Subject emits no subject relation. Report jobs use the report canonical name, Flow timer jobs use the process canonical name, and scheduled Push sends use `PushNotification.Subject`. Subject comes from the persisted association. Core supplies standard relations; unregistered or unavailable RPCs produce no projected link. Sources: `src/Schemata.Scheduling.Foundation/Linking/SchedulingLinkContributor.cs`, `src/Schemata.Resource.Grpc/Runtime/ResourceGrpcLinkTargetResolver.cs`, and `src/Schemata.Transport.Grpc/Linking/GrpcLinkProjector.cs`.

## Error mapping

`ExceptionMappingInterceptor` (registered by `SchemataTransportGrpcFeature`) wraps every unary
call. `RpcStatusBuilder.MapFromCanonical` maps all canonical codes to their gRPC equivalents
and falls back to `Internal` for unrecognized values. Mapped details ride the
`grpc-status-details-bin` trailer as `google.protobuf.Any` values.

`RunJob` returns the operation name and subject from the selected `IScheduler<TJob, TExecution>`.
A missing target returns `NOT_FOUND`; an unrunnable job returns `FAILED_PRECONDITION`.
`WaitOperation` returns the current operation on terminal settlement or at its wait limit.
`CancelOperation` returns `FAILED_PRECONDITION` for a terminal execution.
A cancelled execution is terminal and remains readable while its row is visible. `Blocked`
and `Skipped` also settle with `done = true`; all three carry the error payload described
in [execution state](persistence.md#executionstate). A missing or deleted execution is not found.

## Reflection and metadata

The shared reflection services publish descriptors for mapped Scheduling RPCs in v1 and v1alpha.
`src/Schemata.Transport.Grpc/Proto/GrpcSchema.cs` calls protobuf-net `GetSchema` with proto2 syntax
and the mapped methods, then publishes the parsed descriptors. The Resource runtime model still
marshals the calls; descriptor syntax does not change the message bytes.

## Transport requirements

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-152](https://google.aip.dev/152), [AIP-131](https://google.aip.dev/131)–[AIP-135](https://google.aip.dev/135): configure through standard job methods | Partial: Job CRUD and list use Resource endpoints with Schemata binding and envelopes; see the [standard-method requirements](../resource/aip-interactions.md). | Partial: Job CRUD and list use generated Resource RPCs and reflected messages, with the same [Resource constraints](../resource/aip-interactions.md). |
| AIP-152 and [AIP-136](https://google.aip.dev/136): scheduled job `Run` custom method | Partial: POST `:run` queues an immediate manual execution and returns an operation. The leaf route name is expanded by the adapter rather than bound by a full-name HTTP annotation. | Partial: generated `RunJob` returns a Schemata operation projection rather than the standard operation response. |
| [AIP-151 guidance](https://google.aip.dev/151#guidance): standard operation response and declared types | Partial: `:run` returns a durable operation name and Schemata JSON metadata and result rather than the standard projection. | Partial: `RunJob` is unary and returns the Schemata operation projection. It does not return `google.longrunning.Operation` with `Any` metadata and a result oneof, or declare `operation_info`. |
| [AIP-151 guidance](https://google.aip.dev/151#guidance): shared Operations service | Not implemented: Scheduling routes query, wait for, and cancel executions; `:wait` is a Schemata HTTP binding. | Not implemented: Scheduling RPCs query, wait for, and cancel executions on its generated resource service. `CancelOperation` returns the Schemata operation, not the standard `Empty`. |
| [AIP-151 errors](https://google.aip.dev/151#errors): distinguish submission errors and execution failures | Partial: submission failures use the HTTP error response; terminal execution failures use the Schemata operation's `error` field. | Partial: submission failures use the mapped RPC status; terminal execution failures use the Schemata operation's `error` field rather than the standard `google.rpc.Status` field. |
| [AIP-127](https://google.aip.dev/127): `google.api.http` annotations | Not implemented: routes are mapped independently. | Not implemented: reflected descriptors do not declare HTTP bindings. |
| [AIP-193](https://google.aip.dev/193): canonical errors and details | Partial: the shared exception handler maps dispatched errors, while failures in a finished execution appear in Scheduling's operation error projection. | Partial: the shared interceptor maps request failures to `google.rpc.Status`; a finished execution carries a Schemata operation status instead. |

## Extension points

- Register an `[ResourceMethod]`-style advisor against `SchemataJob` or the `Operation` projection
  to intercept `RunJob` / `CancelOperation` / `WaitOperation`.
- Replace `IScheduler<TJob, TExecution>` for Run or `IOperationService` for Cancel and Wait. To
  replace the action itself, register its closed handler keyed by the entity type and verb.
- To customize a standard RPC while keeping its mapping, register a scoped subclass of the
  closed `ResourceService<,,,>` as described in [Resource gRPC Transport](../resource/grpc-transport.md).
- `[ResourcePackage("scheduler")]` on `SchemataJob` sets the gRPC service-name prefix.

## Caveats

- `ExceptionMappingInterceptor` is required for status mapping; without it every exception
  surfaces as `INTERNAL`.
- Install the execution store and repositories for the default durable scheduling path. The
  initializer resolves the execution store at startup; `RunJob` needs persistence to queue the fire.

## See also

- [Scheduling Overview](overview.md)
- [HTTP Transport](http.md)
- [Jobs](jobs.md)
- [Persistence](persistence.md)
- [Resource gRPC Transport](../resource/grpc-transport.md)
