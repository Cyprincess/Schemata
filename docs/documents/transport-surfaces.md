# Transport surfaces

This inventory identifies the framework's remote entry points and their in-process owners. HTTP and gRPC can share a handler while enforcing distinct wire messages and policies. Install the transport package and activate its mapping for each remote surface you need.

## Where the code lives

- `src/Schemata.Resource.Http/ResourceControllerConvention.cs` and `src/Schemata.Resource.Grpc/ResourceServiceMethodProvider.cs` select Resource operations for each transport. `src/Schemata.Core/Building/ResourceRegistration.cs` holds the enabled operations and methods.
- `src/Schemata.Transport.Grpc/MappedGrpcServiceDescriptorContributor.cs` contributes reflection descriptors for mapped gRPC services. `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs` translates domain errors at the gRPC boundary.
- `src/Schemata.Authorization.Foundation/Controllers/ConnectController.cs`, `src/Schemata.Identity.Foundation/Controllers/AuthenticateController.cs`, and `src/Schemata.Scim/Controllers/ScimDiscoveryController.cs` are HTTP protocol entry points, independent of Resource mappings.

## Resource operations

The stock HTTP and gRPC adapters map each enabled operation registered for their transport.
Application advisors choose naming, entitlement, validation and mutation policy. The framework
owns binding and invocation of that policy, not the application's decisions. **Mapped** describes
an available endpoint; **source-tested** identifies assertions in the repository, not tests
executed for this inventory. Both differ from external client verification.

| Operation | HTTP | gRPC | Selected source evidence |
| --- | --- | --- | --- |
| Create | Mapped: collection POST | Mapped: `Create{Singular}` | `ResourceHttpIdempotencyShould` checks mixed-transport replay and conflicting payload. `ResourceTargetBindingShould` checks access to a committed Create before replay. |
| Get and List | Mapped: GET; a nested List binds the parent from the route | Mapped: unary Get/List; a nested List requires an admitted parent argument | `ResourceTargetBindingShould` checks route/query conflicts, cross-parent cursor denial and invalid gRPC parent. The [read pipeline](resource/read-pipeline.md) defines authorization and projection. |
| Update | Mapped: PATCH | Mapped: `Update{Singular}` | `ResourceTargetBindingShould` checks replay after row-policy changes without repeating the write. Field-mask and freshness decisions are shared. |
| Delete | Mapped: DELETE | Mapped: `Delete{Singular}` | The [delete pipeline](resource/delete-pipeline.md) defines soft and hard outcomes. The registered entity controls which path is available. |
| Custom methods, including soft-delete actions | Mapped when registered: colon action on instance or collection | Mapped when registered: custom unary RPC | `ResourceTargetBindingShould` checks shared DTOs across verbs, target binding and scoped replay on both surfaces. The dispatcher owns [method policy and persistence outcomes](resource/custom-methods.md). |

The [Resource interaction matrix](resource/aip-interactions.md) compares the exact wire contracts.
Mapped actions and equal DTOs alone do not establish end-to-end client parity.

## In-process managers

Identity User/Role and Authorization Application/Scope/Token services are in-process APIs.
The framework does not expose raw manager CRUD over either transport. Security keys, policy,
sessions, and other runtime services likewise have no dedicated remote management mapping.
An application can register its own Resources; that does not change the framework-owned
account, OAuth, or provisioning protocols.

## HTTP protocol surfaces

| Operation group | HTTP | gRPC | Evidence and policy owner |
| --- | --- | --- | --- |
| Authorization, token, UserInfo, device, introspection, revocation and metadata | Protocol-specific; selected [Connect actions and issuer metadata](authorization.md#endpoints) | Not applicable | Authorization owns protocol admission and errors. Profile-specific internal checks and external limits are in the [interoperability matrix](authorization.md#profile-specific-interoperability-evidence). |
| Dynamic client registration and management | Protocol-specific; POST/GET with optional PUT and DELETE | Not applicable | The application manager shares registration state with SCIM. The [registration lifecycle](authorization-token-lifecycle.md#registration-access-token-rotation) distinguishes enabled operations and credentials. |
| SCIM User, Group, Application and discovery | Protocol-specific; routes depend on installed resource handlers | Not applicable | [SCIM’s HTTP matrix](scim-surface-matrix.md) and [provider fixture scope](scim.md#supported-profile-and-verification) cover enabled methods, policy and boundaries. |
| Identity account actions, interaction approval, browser redirects and logout | Mapped HTTP actions; cookies, forms and redirects are HTTP behaviors | No native Identity self-service mapping; not applicable to redirects and cookies | Identity owns [account and authentication behavior](identity.md); Authorization owns its [browser protocol](authorization.md#interaction-redirect). Real-browser and external RP conformance are not verified. |

These protocol-specific HTTP contracts do not imply gRPC counterparts.

## Domain and dispatch surfaces

| Domain and mapped operations | HTTP activation | gRPC activation | Detailed boundary and selected source evidence |
| --- | --- | --- | --- |
| Flow process reads and actions, token/transition reads, token cancellation, definition discovery | `UseFlow().MapHttp()` | `UseFlow().MapGrpc()` | [HTTP](flow/http.md) and [gRPC](flow/grpc.md) list method-specific options. Runtime stores and engines are not raw remote CRUD. |
| Scheduling Job CRUD and Run; execution Get/List/Delete/Cancel/Wait | `UseScheduling().MapHttp()` | `UseScheduling().MapGrpc()` | [Scheduling policy](scheduling/overview.md#resource-security) activates both resource types. `SchedulingManagementSecurityShould` checks filtered lists, denied management writes, and independent automatic firing. |
| Insight unary query | `UseInsight().MapHttp()` | `UseInsight().MapGrpc()` | [Insight transports](insight/transports.md) describe presence and paging. `CanonicalWireShould` asserts omitted, empty and populated Compute cases over JSON and descriptor-built gRPC input. |
| Report definition and snapshot operations, Generate and row Read | `UseReport().MapHttp()` | `UseReport().MapGrpc()` | [Report transports](report/transports.md) list methods. `ReportGrpcCustomMethodShould` compares inline operation output and snapshot rows with direct Insight, including empty results. Scheduling separately maps polling. |
| Push subscription management and Send | `UsePush().MapHttp()` | `UsePush().UseGrpc()` | [Push control plane](push/control-plane.md) owns the method, policy and delivery-result comparison. |
| Quota Reserve, Commit, Release, ListLedger | `UseQuotaAccounting().MapHttp()` | `UseQuotaAccounting().MapGrpc()` | [Quota transports](quota/transports.md) define authorization, subject and policy admission. `QuotaControlGrpcShould` checks mixed-transport state, denied changes and capacity errors using in-repo hosts. |
| Dispatch requests and streams | Host-mapped stream adapters | Host-mapped stream adapters | Unary requests use the host's [dispatch configuration](dispatch/overview.md) (in-process by default, or RabbitMQ for closed registered contracts); [scoped streams](dispatch/streams.md) use a separate in-process dispatcher. |

For changes to a dual-transport native operation, compare binding and policy before dispatch,
allowed and denied outcomes, persisted state or absence of a write, and the projected response
or error on both surfaces. Use the existing domain scenarios. Source fixtures are not external
certification, and operations without a listed scenario are not asserted to have paired coverage.

## Endpoint rate-limit rejections

For endpoints using Schemata rate limiting, HTTP projects the [shared rejection](core/error-model.md#http-transport) as 429. The gRPC transport projects it as `RESOURCE_EXHAUSTED` (8), even when rejection happens before the RPC executes. Both use the same resolved subject and endpoint policy, and project valid retry guidance. A rejection callback that has already started the response keeps control of that response.

## See also

- [Component reference](overview.md)
- [Error model](core/error-model.md)
- [Resource HTTP transport](resource/http-transport.md)
- [Resource gRPC transport](resource/grpc-transport.md)
