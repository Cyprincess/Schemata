# gRPC Transport

`MapGrpc()` activates Resource's gRPC adapter. The feature maps each gRPC-enabled `ResourceService<TEntity,TRequest,TDetail,TSummary>`. Use [the Student guide](../../guides/grpc-transport.md) to activate it and inspect the service. Schemata hosts and describes these endpoints; client proxies are not supplied.

## Where the code lives

| Concern | Source |
| --- | --- |
| Resource services and methods | `src/Schemata.Resource.Grpc/ResourceService.cs`, `src/Schemata.Resource.Grpc/ResourceServiceMethodProvider.cs`, `src/Schemata.Resource.Grpc/ResourceCustomMethod.cs`, `src/Schemata.Resource.Grpc/Runtime/GrpcResourceNaming.cs` |
| Protobuf model and descriptors | `src/Schemata.Resource.Grpc/ResourceGrpcModel.cs`, `src/Schemata.Transport.Grpc/Proto/SchemataProtoModelConfigurator.cs`, `src/Schemata.Transport.Grpc/MappedGrpcServiceDescriptorContributor.cs`, `src/Schemata.Transport.Grpc/Proto/GrpcSchema.cs` |
| Status and link trailers | `src/Schemata.Transport.Grpc/Proto/RpcStatusBuilder.cs`, `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs`, `src/Schemata.Transport.Grpc/Linking/GrpcLinkMetadataInterceptor.cs` |

## Activation and service synthesis

Resource depends on the shared `SchemataTransportGrpcFeature` for interceptors and reflection. Its own `ResourceGrpcModel` configures the types used by the generated calls. The sealed resource registration supplies DTOs, endpoint eligibility, operations, authentication and custom methods. An explicit selector such as `Use<Student>(r => r.MapGrpc())` restricts that registration; otherwise transport attributes apply, or every active adapter if neither attribute is present. An empty operation whitelist preserves explicit custom methods while suppressing standard RPCs.

`ResourceServiceMethodProvider<TService>` registers the standard unary methods and dispatches through `IResourceService<TEntity,TRequest,TDetail,TSummary>` so registered service overrides are honored. The default service retrieves the dispatcher from the active request provider and forwards the HTTP context principal and call cancellation token.

## Routing and method mapping

`GrpcResourceNaming` uses `{Package}.{Singular}Service`, where the package comes from `[ResourcePackage]` or the entity's CLR namespace. Without either, the service is unqualified. `List{Plural}` uses the resource plural; `{Operation}{Singular}` is used for the other standard methods.

| RPC | Request | Response |
| --- | --- | --- |
| `List{Plural}` | `ListRequest`, with query-equivalent fields including `parent`, `filter`, `language`, `order_by`, `show_deleted`, `page_size`, `skip` and `page_token`. | `List{Plural}Response` in reflection, with the resource's plural field, optional `total_size` and `next_page_token`. |
| `Get{Singular}` | `GetRequest` with the full canonical `name`. | Bare `TDetail`. |
| `Create{Singular}` | Bare `TRequest`. A child resource needs its request parent inputs; there is no URI to populate them. | Bare `TDetail`. |
| `Update{Singular}` | Bare `TRequest` with required `name`; optional `etag`, string `update_mask` and other fields depend on the DTO. | Bare `TDetail`, including the current detail for a present empty effective mask on an existing resource. |
| `Delete{Singular}` | `DeleteRequest` with required `name`, optional `etag` and `allow_missing`. | `TDetail` for an `ISoftDelete` entity, `google.protobuf.Empty` for hard Delete. |
| `{Verb}{Singular}` | The registered custom DTO. For instance methods put the full target in its `name` field. | The registered custom response message. |

Update and Delete reject a missing `name` before the Resource dispatcher. On DTOs implementing `IValidation`, standard Create and Update accept `validate_only` and return the preview as the registered detail message. Create, Update and soft Delete use a default message only when the result has no detail, as with a live `NoWrite` outcome. They deserialize empty bytes using `ResourceGrpcModel.Model`, so constructor defaults can appear. A null custom response uses a parameterless constructor when available or an uninitialized instance. The reflected response type is unchanged.

Custom routes carry the verb directly in the dispatcher envelope. Nested collection actions read the parent from a supported request field and carry it in that envelope for authorization. The custom registration's HTTP method and scope do not change the RPC naming rule. See [Custom methods](custom-methods.md).

## Protobuf names and reflection

Clients can send the `update_mask` string field with a zero-length value for a no-op on an existing resource, or omit the field to merge the DTO. An explicit string containing only recognized system fields is also a no-op on an existing resource. A stale tag still yields `Aborted` when freshness is active. See [update masks](update-pipeline.md#field-masks).

`GrpcMarshallers` and reflection both use the configured runtime model. `SchemataProtoModelConfigurator` drops `ICanonicalName.Name`, renames `CanonicalName` to `name`, exposes `IFreshness.EntityTag` as `etag` and names List's resource field from the entity. Other fields use snake_case. Shared names do not make the protobuf message equivalent to HTTP JSON: scalar protobuf types, enum values, maps and presence follow the model. Scalar dictionary fields configured as maps use protobuf map semantics; a null string map value serializes as a key-only entry and decodes as an empty string.

The shared transport maps reflection v1 and v1alpha. `MappedGrpcServiceDescriptorContributor` reads mounted endpoint metadata and builds `proto2` descriptors named `{fully-qualified-service-name}.proto` from the same marshalling model. Reflected enums use prefixed symbols and enum defaults resolved to those symbols. The contributor can also describe mapped proto-first services; additional contributors can supply descriptors. Inspect `grpcurl list` and `describe` rather than inferring names, message tags or types from CLR properties. Resource reflection does not add a blanket UUID4 annotation to `request_id`; see [request identification](aip-interactions.md#create-update-and-delete) for the runtime contract.

## Error mapping

The shared `ExceptionMappingInterceptor` rethrows existing `RpcException` instances and maps `SchemataException` to the canonical gRPC status with a `google.rpc.Status` payload in `grpc-status-details-bin`. `RpcStatusBuilder` packs supported details into `google.protobuf.Any`. Resource validation uses `InvalidArgument`, a freshness mismatch uses `Aborted`, and the residual-filter scan cap uses `FailedPrecondition`. Call cancellation maps to `Cancelled`; other unexpected exceptions map to `Internal`.

## Semantic link trailers

The shared `GrpcLinkMetadataInterceptor` uses the gRPC-keyed link contributors. Resource contributes standard links from the current request scope; its resolver projects only mapped targets using `GrpcResourceNaming`. A custom method can return another registered resource, and standard links use the owner resolved from the response canonical name. The `link` trailer uses full `/{service.FullName}/{Method}` targets and attributes for inputs such as `name`, `parent`, `filter` and `page_token`. Clients retain `name` and `next_page_token` in the body. The gRPC trailer is a Schemata projection, not an HTTP Link header defined by [RFC 8288](https://www.rfc-editor.org/rfc/rfc8288#section-3).

## Extension points

- Register a subclass as the scoped implementation of the closed `ResourceService<,,,>` type to override behavior without changing its existing RPC registration.
- Use `[ResourcePackage("myapi")]` to choose the service name prefix.
- `WithAuthentication("scheme")` adds transport authentication and the dispatcher authentication wrap; resource-specific schemes take precedence. `WithAuthorization()` separately enables coarse and handler-stage authorization. Anonymous operations carry transport exemptions.

## See also

- [HTTP transport](http-transport.md)
- [Resource API interactions and AIPs](aip-interactions.md)
