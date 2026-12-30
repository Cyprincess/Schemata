# Scheduling HTTP transport

The Scheduling HTTP transport exposes `SchemataJob` and `SchemataJobExecution` as resources. `MapHttp()` is the concrete Scheduling extension that activates `SchemataSchedulingHttpFeature`; its dependencies supply Resource HTTP behavior. Resource and method requests enter dispatcher wraps, including enabled authentication and coarse authorization, before Scheduling handler stages.

## Where the code lives

| Package                        | Key files                                                                                                                                                                                                      |
| ------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Scheduling.Http`     | `Features/SchemataSchedulingHttpFeature.cs`, `Extensions/SchemataBuilderExtensions.cs`                                                                                                                         |
| `Schemata.Scheduling.Foundation` | `RunJobHandler.cs`, `CancelOperationHandler.cs`, `WaitOperationHandler.cs`                                                                                                                                     |
| `Schemata.Scheduling.Skeleton`   | `RunJobRequest.cs`, `WaitOperationRequest.cs`, `OperationMapper.cs`, `Entities/SchemataJob.cs`, `Entities/SchemataJobExecution.cs`                                                                             |

## Activation

```csharp
schema.UseScheduling()
      .MapHttp()
      .WithJob<HelloJob>("*/5 * * * *");
```

`MapHttp()` activates `SchemataSchedulingHttpFeature` and returns the same `SchedulingBuilder`. The feature depends on Scheduling and Resource HTTP features; those dependencies provide scheduling runtime and shared HTTP transport behavior.

## Feature registration

`SchemataSchedulingHttpFeature.ConfigureServices` performs two steps:

1. Registers the three custom-method handlers as scoped services — `RunJobHandler<TJob, TExecution>`,
   `CancelOperationHandler`, `WaitOperationHandler` — plus the mapper that projects
   `SchemataJobExecution` to Scheduling's `Operation` DTO (`OperationMapper.FromExecution`).
2. Registers two resources tagged with `HttpResourceAttribute.Name`:
   - `SchemataJob` (entity = request = detail = summary), with the `:run` custom method on
     `RunJobHandler<TJob, TExecution>`, which executes `TriggerJobRequest<TExecution>` directly
     through `IRequestExecutor` in the current `AdviceContext`.
   - `SchemataJobExecution` projected through the `Operation` DTO (request = detail = summary =
     `Operation`), with `Operations = [Get, List, Delete]` and the `:cancel` / `:wait` custom
     methods (`CancelOperationHandler` passes the current `AdviceContext` to
     `IOperationService.CancelAsync`).

The resource registrations route through `SchemataResourceFeature`, so all routing, controller
synthesis, and convention rewriting happen in the Resource transport pipeline.

## Routing and method mapping

`SchemataJob` carries `[CanonicalName("jobs/{job}")]`, so the Resource HTTP transport mounts it at
`/v1/jobs`. `SchemataJobExecution` is projected through `Operation`, and both carry
`[CanonicalName("operations/{operation}")]`, mounting at `/v1/operations`.

| Method | Route | Action |
| --- | --- | --- |
| `GET` | `/v1/jobs` | List jobs |
| `POST` | `/v1/jobs` | Create a job |
| `GET` | `/v1/jobs/{name}` | Get a job |
| `PATCH` | `/v1/jobs/{name}` | Update a job |
| `DELETE` | `/v1/jobs/{name}` | Delete a job |
| `POST` | `/v1/jobs/{name}:run` | Queue a fire and return an operation |
| `GET` | `/v1/operations` | List executions |
| `GET` | `/v1/operations/{name}` | Get an execution |
| `DELETE` | `/v1/operations/{name}` | Delete the operation record |
| `POST` | `/v1/operations/{name}:cancel` | Request cancellation |
| `POST` | `/v1/operations/{name}:wait` | Poll for terminal state |

`Operations` on `SchemataJobExecution` is set to `[Get, List, Delete]`; `Create` and `Update` are
not synthesized. The `:run` handler returns a Schemata `Operation` for the persisted submission.
The caller can poll `GET /v1/operations/{name}` or call `:wait`; a wait that reaches its limit can
return `done = false`. `:cancel` returns the current operation after the guarded cancellation attempt.
These are Scheduling resource routes; see the [AIP-151 comparison](grpc.md#transport-requirements).

## Request and response wire format

`SchemataTransportHttpFeature` (pulled in by the resource HTTP transport) configures
`SchemataJsonTraits.Apply`, which projects `ICanonicalName.Name` away, renames
`CanonicalName` to `name`, `IFreshness.EntityTag` to `etag`, and `IEntitiesResult<TEntity, TItem>.Entities` to
the resource's plural (`jobs`, `operations`). Property names then go through snake_case via the
configured `PropertyNamingPolicy`.

### Related resource links

Scheduling.Foundation supplies domain relations to the shared HTTP link projector. A job response includes an `executions` link to `/v1/operations?filter=job%3D%22jobs%2Fexample%22` for `jobs/example`. The filter selects executions belonging to that canonical job. An operation includes a `job` link when its metadata has an originating job. Registered resource packages determine the actual target prefixes.

An explicit canonical Subject appears on jobs and in `Operation.Metadata.Subject`. A `subject` link is projected only when the referenced resource and its Get operation are addressable through HTTP. An absent `Subject` emits no subject link. Report and Flow producers set their canonical resource names; Push callers supply `PushNotification.Subject`. Core supplies standard relations independently. Sources: `src/Schemata.Scheduling.Foundation/Linking/SchedulingLinkContributor.cs`, `src/Schemata.Scheduling.Skeleton/OperationMapper.cs`, and `src/Schemata.Transport.Http/Linking/HttpLinkProjector.cs`.

`RunJobRequest` and `WaitOperationRequest` live in `Schemata.Scheduling.Skeleton`;
`CancelOperationRequest` lives in `Schemata.Scheduling.Foundation`:

```csharp
public sealed class RunJobRequest        // POST /v1/jobs/{name}:run
{ public Dictionary<string, string?>? Variables; }

public sealed class CancelOperationRequest // POST /v1/operations/{name}:cancel
{ }

public sealed class WaitOperationRequest // POST /v1/operations/{name}:wait
{ public TimeSpan? Timeout; }
```

All three requests implement `IRequestPrincipal`; the resource method pipeline binds
`HttpContext.User` before dispatch. `RunJobHandler` starts with the persisted job variables and overlays
`RunJobRequest.Variables` for this fire. Omitting the overrides leaves the stored values in effect.
The operation name and subject come from the execution returned by the selected scheduler.

## Error mapping

The Resource HTTP transport's `UseExceptionHandler` covers every scheduling endpoint. A
`SchemataException` writes `Response.StatusCode = ex.Code` with body
`ex.CreateErrorResponse(context.TraceIdentifier)`; any other exception wraps as a 500
`SchemataException(ErrorCodes.Internal)`. `WaitOperationHandler` responds 200 with the current
`Operation` immediately when the execution is terminal, including `Blocked` and `Skipped`.
Otherwise, it polls up to its 30-second cap and returns the current snapshot. A missing
execution surfaces as 404. Cancelling an already-terminal operation or running a job that cannot
be resolved for execution returns 412 (`FAILED_PRECONDITION`). See [terminal outcomes](persistence.md#executionstate)
and [transport requirements](grpc.md#transport-requirements).

## Reflection and metadata

The MVC route table is the HTTP surface description; there is no separate reflection endpoint.
`OPTIONS` is not synthesized.

## Extension points

- Register an `IResourceMethodRequestAdvisor<TEntity, TRequest, TResponse>` for the job or
  execution entity and the matching method DTO to inspect or handle a request.
- Replace `IScheduler<TJob, TExecution>` for `:run` or `IOperationService` for `:cancel` and `:wait` to customize
  the runtime operation. To replace an action itself, register its closed
  `IRequestHandler<TRequest, TResponse>` keyed by `(entityType, verb)` before Resource
  installs its default. These changes apply to the shared dispatch, not just MVC.

## Caveats

- The transport is unary. `:wait` is a server-side long poll bounded by `WaitOperationRequest.Timeout`
  and the server cap.
- The default `:run` path requires a persistence provider and execution store to create the
  addressable operation before returning.

## See also

- [Scheduling Overview](overview.md)
- [gRPC Transport](grpc.md)
- [Jobs](jobs.md)
- [Persistence](persistence.md)
- [Resource HTTP Transport](../resource/http-transport.md)
