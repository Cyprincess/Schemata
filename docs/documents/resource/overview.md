﻿# Resource overview

`ResourceOperationHandler<TEntity,TRequest,TDetail,TSummary>` implements List, Get, Create, Update, and Delete. HTTP and gRPC submit typed request envelopes through `IRequestDispatcher`, so dispatcher-wrap policy and handler-stage policy receive the same explicit `AdviceContext` instance.

## Where the code lives

| Source | Role |
| --- | --- |
| `src/Schemata.Core/Building/ResourceRegistry.cs` | Copies registration inputs and publishes sealed snapshots |
| `src/Schemata.Resource.Foundation/Extensions/ServiceCollectionExtensions.cs` | Installs the Resource handler and advisor graph |
| `src/Schemata.Resource.Foundation/ResourceOperationHandler.cs` | Shared dependencies and execution helpers for standard verbs |
| `src/Schemata.Resource.Foundation/ResourceMethodOperationHandler.cs` | Instance load and inner dispatch for custom verbs |

## Type roles

| Type | Role |
| --- | --- |
| `TEntity` | Persistent resource entity |
| `TRequest` | Create and Update payload |
| `TDetail` | Get, Create, and Update response detail |
| `TSummary` | List item |

All four types implement `ICanonicalName`. The shortened `Use<...>()` overloads fill trailing roles from the preceding type.
`[Resource<TEntity, TRequest>]` selects the entity for both response roles; `[Resource<TEntity, TRequest, TDetail>]`
selects the detail for both. Use four type arguments to specify each role.

## Registration and transports

`UseResource()` returns `SchemataResourceBuilder`, which implements `IResourceBuilder`. Register each resource explicitly with `Use<...>()` or `AddResource<TEntity>()`; an attribute alone does not register endpoints.

```csharp
using Microsoft.AspNetCore.Builder;

// In the web host with Student DTOs and a registered Bearer scheme:
builder.UseSchemata(schema => {
    schema.UseSecurity();
    schema.UseResource()
          .WithAuthentication("Bearer")
          .WithAuthorization()
          .MapHttp()
          .MapGrpc()
          .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
});
```

`WithAuthentication` and `WithAuthorization` activate separate stages through the shared resource-builder extensions in Core. `MapHttp()` and `MapGrpc()` activate the Resource transport features for the host. The resource registration selects which of those adapters expose the resource; see [Security](../security.md) for scheme and policy requirements.

`ResourceAttribute` and `ResourceMethodAttribute` are mutable configuration inputs. `ResourceRegistry` copies them during registration and publishes get-only `ResourceRegistration` and `ResourceMethodRegistration` snapshots when first read. `Resources`, `GetResource`, and `GetMethods` share that sealed result; register every resource before reading the registry. Later changes to the input attributes, endpoint arrays, operation arrays, and custom-method lists leave the installed routes and policies unchanged.

When input `Endpoints` is null, the registration input-copy boundary resolves `[HttpResource]` and `[GrpcResource]` declarations from the entity. Without endpoint declarations, the resource uses every enabled adapter. An explicit empty endpoint list selects every enabled adapter even on a transport-decorated entity. The resulting snapshot supplies HTTP discovery, gRPC routes, and reflection; these runtime consumers read the copied policy. Source: `src/Schemata.Core/Building/ResourceRegistration.cs`.

Repeated registration of one entity requires the same entity/request/detail/summary tuple. An unset authentication scheme, page size, total-size policy, or operation whitelist can be supplied by a later registration. Conflicting explicit values fail at the registration call before installing that registration's services. Explicit empty operations suppress every standard method; custom methods remain available. Endpoint restrictions are copied and unioned, with an unrestricted registration exposing the resource on every enabled transport. Equivalent custom methods deduplicate by verb; a conflicting handler, scope, or HTTP method fails.

The builder and `AddResource` use the same registry. Its merged snapshots supply handler wiring, paging, authentication, HTTP conventions, gRPC model configuration, and reflection. Resource naming remains owned by the entity's `ResourceNameMetadata`, independently of request/detail/summary DTOs. Source: `src/Schemata.Core/Building/ResourceRegistry.cs`, `ResourceRegistration.cs`, and the Resource Foundation registration extensions.

`WithoutCreateValidation()`, `WithoutUpdateValidation()`, `WithoutFreshness()`, `WithoutCreateIdempotency()`, `WithoutUpdateIdempotency()`, and `WithoutMethodIdempotency()` select the stages installed for the host. The shared registry applies these choices when resources register and when feature configuration installs the shared pipeline into the host collection. Choices can precede resource registration or follow it; repeated `UseResource()` retains them. Each exclusion is independent: `WithoutFreshness()` removes built-in freshness checks and the default response ETag provider while preserving host-supplied providers, and `WithoutMethodIdempotency()` removes only the custom-method idempotency wrap while freshness on custom methods stays installed. The idempotency exclusions remove the matching wraps, so an uninstalled wrap never touches the cache. Request-validation exclusions leave entity validation active at the handler dry-run boundary and during repository mutation.

## Dispatcher-wrap pipeline

Resource registration adds the following wraps for the closed request envelopes. The dispatcher runs before segments in ascending `SecurityOrders` order and runs after segments in reverse order.

| Order | Before work | After work |
| --- | --- | --- |
| `Authentication` | Authenticates non-anonymous operations. | |
| `Authorization` | Matches the verb and resource permission for non-anonymous operations. | |
| `Sanitize` | Clears server-managed fields from Create and Update payloads. | |
| `Validation` | Runs Create and Update request validation. | |
| `Idempotency` | Checks request identification. Live requests may reserve or replay. | Settles live reservations with the fully shaped payload when available. |
| `ResponseFamily` | | Shapes list summaries and detail responses. |

The idempotency advisor holds its reservation in local invocation state. Registration selects whether the wrap is installed; cache identity and serialized payloads stay in the reservation and request objects, not in `AdviceContext`.

The idempotency wrap associates a `ResourceDispatchExecution` with an identified live dispatch. Standard Create and Update previews check the request ID, caller and any retained payload conflict without reserving or replaying. Live Create and Update record commit and rollback on their unit of work. For custom methods, a non-null business-handler response counts as completion for replay. A null response after the handler starts leaves completion unknown. See [custom methods](custom-methods.md) and [idempotency](create-pipeline.md#idempotency) for settlement conditions.

Detail shaping derives `IChild.Parent` from the returned canonical name. Default Get and live Update with an empty effective mask compute the tag from the loaded entity, even if the detail omits its concurrency stamp. Default live Create and Update that write use the returned detail as the tag source; the default provider needs a nonempty concurrency stamp on that detail. Previews omit the stored or prospective freshness fields from the mapped detail. List-response wraps derive parent values for summaries.

## Handler stages

Handlers retain work that needs a loaded entity or a query container:

```text
handler request stage: entitlement predicate and container-scoped policy
  map or load entity
    handler entity stage: instance access, freshness, and entity policy
      update mask mapping and entity validation
        create canonical-name resolution and uniqueness check
          repository work and commit
```

Access advisors pass the mapped entity on Create and the loaded entity on Get, Update, Delete, and instance methods. Entitlement advisors apply provider predicates to the request container, including for anonymous query operations. The provider's second type argument is the operation's payload, such as `GetRequest` or `ListRequest`, rather than always the resource's write DTO.

## Custom methods

`ResourceMethodOperationHandler<TEntity,TRequest,TResponse>` dispatches a `ResourceMethodRequest<TEntity,TRequest,TResponse>` with the verb, payload, caller, and the addressed instance name or collection parent. Authentication, authorization, response shaping and idempotency use that envelope. The Resource dispatch handler then runs method advisors, loads an instance target when needed, and dispatches the inner method request. Collection methods skip instance entitlement generation while retaining collection authorization.

## Security behavior

Authentication and authorization are independent. Every coarse denial returns `PERMISSION_DENIED` for the operation being attempted. On an authorized instance lookup that finds no row, the handler checks whether its application policy permits disclosing the absence before returning `NOT_FOUND`. See [Security](../security.md#three-authorization-responsibilities) for the target, instance, and missing decisions.

`IAccessProvider<TEntity, TPayload>` and `IEntitlementProvider<TEntity, TPayload>` can be replaced for a resource and operation payload. A custom `IPermissionResolver` or `IPermissionMatcher` changes the default coarse permission policy.

## Resource result types

| Operation | Result |
| --- | --- |
| Create | `CreateResultBase<TDetail>` |
| Get | `GetResultBase<TDetail>` |
| Update | `UpdateResultBase<TDetail>` |
| Delete | `DeleteResultBase<TDetail>` |
| List | `ListResultBase<TEntity, TSummary>` |

## See also

- [Create pipeline](create-pipeline.md)
- [Read pipeline](read-pipeline.md)
- [Update pipeline](update-pipeline.md)
- [Delete pipeline](delete-pipeline.md)
- [Custom methods](custom-methods.md)
- [Security](../security.md)
