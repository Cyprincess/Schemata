# Transport surfaces

This inventory identifies the framework's remote entry points and their in-process owners. A shared handler does not imply identical wire messages or policies. Install the transport package and activate its mapping for each remote surface you need.

## Where the code lives

- `src/Schemata.Resource.Http/ResourceControllerConvention.cs` and `src/Schemata.Resource.Grpc/ResourceServiceMethodProvider.cs` select Resource operations for each transport. `src/Schemata.Core/Building/ResourceRegistration.cs` holds the enabled operations and methods.
- `src/Schemata.Transport.Grpc/MappedGrpcServiceDescriptorContributor.cs` contributes reflection descriptors for mapped gRPC services. `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs` translates domain errors at the gRPC boundary.
- `src/Schemata.Authorization.Foundation/Controllers/ConnectController.cs`, `src/Schemata.Identity.Foundation/Controllers/AuthenticateController.cs`, and `src/Schemata.Scim/Controllers/ScimDiscoveryController.cs` are HTTP protocol entry points, independent of Resource mappings.

## Resource operations

`MapHttp()` and `MapGrpc()` on the Resource builder activate the HTTP and gRPC features. Register the entity and operation set for the respective transport. Both adapters dispatch to the Resource pipeline; writes go through the resource mutation path.

| Operation | HTTP | gRPC | Shared behavior and boundary |
| --- | --- | --- | --- |
| Create | `POST` on the collection | `Create{Singular}` | Application naming policy supplies the resource ID. |
| Get and List | `GET` on the resource or collection | `Get{Singular}`, `List{Plural}` | Binding and encoding are transport-specific. See [Read pipeline](resource/read-pipeline.md). |
| Update | `PATCH` on the resource | `Update{Singular}` | The request's field mask and freshness precondition are processed by the update pipeline. |
| Delete | `DELETE` on the resource | `Delete{Singular}` | Soft deletion and deletion-specific options depend on entity capabilities. |
| Undelete, expunge, purge, and application actions | Colon-suffixed resource, collection, or operation path | Custom unary RPC | Registration controls availability; routing and RPC names are distinct projections of each registered operation. |

See [Resource interactions](resource/aip-interactions.md) for requirement-by-requirement HTTP and gRPC assessments, including binding, authorization, pagination, and error shape.

## Security and provisioning protocols

| Surface | HTTP | gRPC | Owner and boundary |
| --- | --- | --- | --- |
| OAuth and OpenID Connect | `/Connect` actions for enabled endpoint features; discovery and keys through `UseWellKnown()` | Not applicable to these protocol endpoints | [Authorization](authorization.md) owns grants, browser interactions, tokens, and discovery. |
| Dynamic client registration | `/Connect/Register`; `UseDynamicClientRegistration()` enables create/read, with `UseRegistrationReplace()` and `UseRegistrationDelete()` for the other methods | Not applicable to this protocol | The registration handler and application manager share client metadata with the configured application store. |
| SCIM provisioning and discovery | `/scim/v2`; `UseScim()` on Identity registers Users and Groups, and `UseScim()` on Authorization registers Applications | Not applicable to this protocol | See the [SCIM surface matrix](scim-surface-matrix.md) for methods, limits, and discovery. |
| Account and browser actions | The Identity authentication controller and enabled Authorization interaction features | No native counterpart | Cookies, forms, and redirects are handled at the HTTP edge. |
| Native Identity and Authorization managers | No automatic manager CRUD mapping | No automatic manager CRUD mapping | User, Role, Application, Scope, and Token managers remain in-process APIs. A host can separately register application resources; SCIM is a distinct protocol surface. |
| Security keys, policy, and sessions | No raw security-store management API | No native security-store management API | Resolve the appropriate Security service in process. |

## Domain and messaging surfaces

| Domain | HTTP activation | gRPC activation | Owner and boundary |
| --- | --- | --- | --- |
| Flow | `UseFlow().MapHttp()` | `UseFlow().MapGrpc()` | Process control and definition discovery. See [HTTP](flow/http.md) and [gRPC](flow/grpc.md) for the registered methods. |
| Scheduling | `UseScheduling().MapHttp()` | `UseScheduling().MapGrpc()` | Scheduled job and operation resources. See [HTTP](scheduling/http.md) and [gRPC](scheduling/grpc.md). |
| Insight | `UseInsight().MapHttp()` | `UseInsight().MapGrpc()` | Both map a unary query into the same dispatcher; see [Insight transports](insight/transports.md). |
| Report | `UseReport().MapHttp()` | `UseReport().MapGrpc()` | Report definition and snapshot resources. Map Scheduling separately to poll generation operations. See [Report transports](report/transports.md). |
| Push | `UsePush().MapHttp()` | `UsePush().UseGrpc()` | Dedicated control-plane contracts; see [Push control plane](push/control-plane.md). |
| Quota | `UseQuotaAccounting().MapHttp()` | `UseQuotaAccounting().MapGrpc()` | Dedicated accounting and control contracts; see [Quota transports](quota/transports.md). |
| Messaging | Host-mapped HTTP stream adapter | Host-mapped gRPC stream adapter | Request and stream dispatch are in-process APIs. The RabbitMQ adapter is a separate broker transport. See [Streams](messaging/streams.md). |

## See also

- [Component reference](overview.md)
- [Error model](core/error-model.md)
- [Resource HTTP transport](resource/http-transport.md)
- [Resource gRPC transport](resource/grpc-transport.md)
