# AIP business logic

Use this reference to place resource actions, asynchronous work, authorization, and errors in the component that owns them. [AIP interactions](aip-interactions.md) owns the operation and transport contracts. [AIP modeling](aip-modeling.md) owns resource shape and field behavior.

## Where the code lives

- `src/Schemata.Resource.Foundation/ResourceMethodOperationHandler.cs` runs the resource method before inner dispatch.
- `src/Schemata.Scheduling.Skeleton/OperationMapper.cs` projects persisted execution records.
- `src/Schemata.Resource.Foundation/Advisors/AuthorizeHelper.cs` handles instance and missing-target authorization.
- `src/Schemata.Transport.Http/Extensions/ApplicationBuilderExtensions.cs` and `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs` map errors at the transport boundary.

## Select one business owner

| Need | Owner |
| --- | --- |
| Invariant shared by all writes | Repository advisor or a domain persistence mechanism |
| Policy on the whole request or response | Dispatcher wrap, such as authentication, coarse permission checking, validation, request replay, or response shaping |
| Policy needing a query container or loaded entity | Handler advisor, such as entitlement filtering, instance access, or freshness checks |
| Immediate business transition or side effect | Custom-method handler |
| Durable multi-step process, wait, compensation, or external event | Flow |
| Deferred, periodic, or recoverable background execution | Scheduling |
| Route, principal propagation, encoding, or error projection | HTTP or gRPC adapter |

Use standard Update for changes to client-settable fields. The Resource handler runs request and entity advisors, maps into the loaded entity, stages the change and commits its unit of work (`src/Schemata.Resource.Foundation/ResourceOperationHandler.Update.cs`). Use a named custom method when the caller is asking the service to take an action instead. The Resource method pipeline loads an instance for policy checks and dispatches the action's request to the application handler. The [business action recipe](../../cookbook/resource-business-action.md) shows where to enforce the transition and observe the write outcome.

Flow `ProcessPersistence.ExecuteAsync` joins its process, token, transition, source, and compensation repositories to one unit of work. Let event and timer bridges resume the process rather than copy its transition rules. In Scheduling, `DefaultScheduler.TriggerAsync` persists a pending execution before returning; `JobExecutionDispatcher` claims due rows and records their settlement. The trigger write has its own persistence boundary. When a business write and job trigger must agree, the application owns that handoff. See [Flow runtime](../flow/runtime.md) and [Scheduling persistence](../scheduling/persistence.md).

## Requirement matrix

The statuses apply to individual requirements on the registered Resource or Scheduling surface, not to an entire AIP. See [status vocabulary](aip-modeling.md#status-vocabulary). A named transport must be enabled before these paths are exposed.

| Primary requirement | HTTP | gRPC | Runtime evidence and gap |
| --- | --- | --- | --- |
| [AIP-151: response and polling](https://google.aip.dev/151). For significant-duration work, return a unary `google.longrunning.Operation`, annotate response and metadata types, and implement the shared `Operations` service. | Partial | Partial | Scheduling exposes an addressable Schemata `Operation` projection, with Get, List, Delete, `:cancel`, and `:wait`. Success `response.output` is raw JSON on HTTP and a string on gRPC. Neither is the `Any` result defined in [`operations.proto`](https://github.com/googleapis/googleapis/blob/master/google/longrunning/operations.proto). gRPC registers neither `operation_info` nor `google.longrunning.Operations`. See `SchedulingResourceRegistration`, `OperationMapper`, and `OperationResponse`. |
| [AIP-151: start and execution errors](https://google.aip.dev/151#errors). Start failure uses the ordinary error response; execution failure uses `google.rpc.Status` in `Operation.error`. | Partial | Partial | `RunJobHandler` calls `IScheduler.TriggerAsync` before returning the projection. `OperationMapper` marks `Succeeded`, `Failed`, `Cancelled`, `Blocked`, and `Skipped` as done. Failed, blocked, and skipped executions use `UNKNOWN`; cancelled executions use `CANCELLED`. `OperationStatus` carries code and message without `google.rpc.Status.details`. |
| [AIP-152: Job and Run](https://google.aip.dev/152). A Job should have standard configuration methods and a `Run` method; Run requires POST and `:run`, and should return an LRO resolving to a `Run…Response`. | Partial | Partial | `SchedulingResourceRegistration` exposes Jobs and uses the custom-method adapters for POST `:run` and `RunJob`. The persisted execution is separately addressable. The return type has the AIP-151 gaps above; gRPC also lacks the annotated Run request and resolved `RunJobResponse` contract. |
| [AIP-153: import and export](https://google.aip.dev/153). Model the import source or export destination, POST request, result, and execution failures; use an LRO where required. | Not implemented | Not implemented | Resource, Scheduling, and Flow registration contain no dedicated import/export contract. A custom method or scheduled handler alone does not implement this AIP. |
| [AIP-193: error envelope and canonical status](https://google.aip.dev/193). Use `google.rpc.Status` and canonical `google.rpc.Code`; JSON-transcoded errors use the HTTP status in `error.code` and canonical text in `error.status`. | Partial | Partial | The HTTP exception handler projects `SchemataException` into the JSON error envelope with the exception's HTTP code. The gRPC exception interceptor emits `Google.Rpc.Status` in `grpc-status-details-bin` and `RpcStatusBuilder` maps all defined canonical codes; unmapped strings fall back to `INTERNAL`. The shared path covers mapped exceptions. See [Error model](../core/error-model.md#protocol-requirements) for status-code differences and errors outside that path. |
| [AIP-216: invalid state transition error](https://google.aip.dev/216#state-transition-methods). A disallowed transition must return `FAILED_PRECONDITION` (HTTP 400). | Enforced for `InvalidTransition`: HTTP 400 with `error.status` set to `FAILED_PRECONDITION` | Enforced for `InvalidTransition`: gRPC `FAILED_PRECONDITION` | Use `SchemataResourceErrors.InvalidTransition<TEntity>` in the custom-method handler. Both transports preserve the supplied reason, resource and violation details. Ordinary failed preconditions retain HTTP 412, including write vetoes reported with `PreconditionFailed<TEntity>`. |
| [AIP-216: allowed transitions](https://google.aip.dev/216#state-transition-methods). The action's state rule determines whether the transition may proceed. | Application responsibility | Application responsibility | The handler checks the state, chooses the rejection reason and commits an allowed transition. The framework does not supply a state rule for application resources. |
| [AIP-193: typed details and stability](https://google.aip.dev/193#status-details). Include `ErrorInfo`, at most one detail of each type, stable `(reason, domain)`, and request-specific message parameters in metadata. | Partial | Partial | `SchemataException.CreateErrorResponse` inserts `ErrorInfo` if absent and supplies a domain when one is missing. HTTP writes runtime-typed details; `RpcStatusBuilder` packs supported [`error_details.proto`](https://github.com/googleapis/googleapis/blob/master/google/rpc/error_details.proto) detail types and drops unrecognized ones. The framework does not enforce field syntax, global domain uniqueness, unique detail types, semantic reason stability, or metadata evolution. |
| [AIP-193: localization and help](https://google.aip.dev/193#localizedmessage). Provide localized details where possible and supplemental help when the error needs it. | Partial | Partial | The shared response builder can produce a localized detail from a supplied locale and resolvable template. Applications author the message and add help links when needed. The transport's ability to emit the detail is not a validation of its content. |
| [AIP-194: Automatic retry configuration](https://google.aip.dev/194#guidance). Automatic retries apply to eligible unary, non-transactional client calls without unintended repeat effects. | Not applicable to the hosted HTTP server | Not applicable to gRPC server registration and reflection | Client retry configuration is **Application responsibility**. Re-run an eligible transaction as a unit, not a failed step in isolation. A canonical status, `RetryInfo`, or `Retry-After` cannot establish that an unknown commit is safe to repeat. |
| [AIP-211: check authorization before request validation](https://google.aip.dev/211#guidance). | Partial | Partial | With authorization activated, `AuthorizationPipelineAdvisor` runs before Resource sanitization, request-validation, and handler lookup. HTTP model binding and MVC validation can fail before the controller dispatches. gRPC unmarshalling is also outside the wrap, and `ResourceService.UpdateAsync` rejects a missing target before dispatch. Instance ACLs may depend on a subsequent load. |
| [AIP-211: decline the attempted operation without revealing existence](https://google.aip.dev/211#multiple-operations). A failed check must return `PERMISSION_DENIED`; the guidance recommends a non-disclosing message and avoiding checks for unrelated operations. | Enforced | Enforced | On the activated, non-anonymous Resource path, `AuthorizationPipelineAdvisor` and `AuthorizeHelper` produce `PERMISSION_DENIED` with the attempted permission and requested name or a collection/type fallback. They never use a same-target Get check to decide another verb's denial. Authentication failures and failures before the advisor path are separate. |
| [AIP-211: disclose a miss when authorized to read the parent's children](https://google.aip.dev/211#guidance). This is recommended when absence prevents judging target authorization. | Extension point | Extension point | `ResourceAccessStage` calls the access provider at `Target` after a lookup miss. Only `Indeterminate` invokes `Missing` with the parent derived by `ResourceNameDescriptor.ParentOf`; root or malformed names provide no parent. Implement parent read-children policy in the provider. The default matches the requested operation permission and does not infer a parent permission. A denial or undecided `Missing` returns `PERMISSION_DENIED`. |

The shared error message schema is defined in [`google/rpc/status.proto`](https://github.com/googleapis/googleapis/blob/master/google/rpc/status.proto). See [Error model](../core/error-model.md) for Schemata's envelope and [Security](../security.md) for activation and access decisions.

## Caveats

The coarse target carries the requested name for addressed operations and the bound parent for List. Standard
Create uses a type-level collection target without a parent. Its handler checks access against the mapped
entity after parent binding, including on a preview. In contrast, collection custom methods authorize the
parent carried on their dispatcher envelope, which comes from the HTTP route or the supported gRPC request
field. Use handler-stage policy for business authorization that depends on rows or additional state.
`UseSecurity()` supplies providers; activate resource authentication and authorization independently.

## Before exposing an action

1. Choose the owner of the action and keep the write and domain preconditions there.
2. Activate authentication and authorization as needed; trace a denied call and an authorized miss on each exposed transport.
3. Check that the committed write, response, and replay rules agree when an advisor blocks the mutation or when a response fails after commit.
4. Publish the actual HTTP and protobuf responses. Document the differences when exposing Scheduling's operation projection rather than the shared Google LRO contract.

## See also

- [Custom methods](custom-methods.md)
- [Error model](../core/error-model.md)
- [Security](../security.md)
