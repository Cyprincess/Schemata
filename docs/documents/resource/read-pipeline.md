# Read Pipeline

List and Get dispatch `ListResourceQueryRequest<TEntity,TSummary>` and `GetResourceQueryRequest<TEntity,TDetail>`. Authentication and coarse authorization wrap the handler when the resource builder enables them. Entitlement and access checks that need a query container or entity run inside the handler.

## Where the code lives

- Standard read handlers: `src/Schemata.Resource.Foundation/ResourceOperationHandler.List.cs`, `src/Schemata.Resource.Foundation/ResourceOperationHandler.Get.cs`.
- Coarse authorization and missing-target policy: `src/Schemata.Security.Skeleton/Advisors/AuthorizationPipelineAdvisor.cs`, `src/Schemata.Resource.Foundation/Advisors/ResourceAccessStage.cs`, `src/Schemata.Resource.Foundation/Advisors/AuthorizeHelper.cs`.

## List

The handler validates and applies the collection parent before request-container advisors run. HTTP always derives that parent from the route; a query `parent` cannot replace it. gRPC reads `parent` from the message and requires an explicit supported parent for nested collections. The handler applies filter, order and page inputs after the request-container stage. List access receives the request with a null entity. The handler maps eligible rows to summaries and returns `ListResultBase<TEntity,TSummary>`; the response wrap derives the parent on summaries implementing `IChild`. See [Filtering](filtering.md#pagination) for continuation rules, ordering and count modes.

Null summary mappings are skipped; look-ahead and advancement count source rows before summary mapping, or residual-matching rows when a residual predicate is active. Clients must follow `next_page_token` rather than infer completion from the number of mapped summaries. The static summary DTO is the List result schema; there is no per-request response trimming stage.

## Get

The handler uses `GetRequest.CanonicalName ?? GetRequest.Name` to build name predicates, applies request-container advisors, and loads with `QueryOptions(IgnoreSoftDelete: true)`. It can return a soft-deleted resource if the configured access policy allows it. Entity advisors inspect the loaded row before the mapper produces the detail.

The default Get computes `IFreshness.EntityTag` from the loaded entity. The default provider uses the entity's nonempty `IConcurrency.Timestamp`; the detail does not need to expose that stamp. For a replacement Get handler or a Get advisor returning `Handle`, the framework preserves a supplied tag and uses the returned detail to fill a missing tag when a provider is registered. This also applies when a replacement handler delegates to the built-in handler and returns a detail without a tag. `WithoutFreshness()` omits the default provider and freshness checks; a host can still register its own tag provider.

## Access and missing targets

Coarse denial returns `PERMISSION_DENIED` for Get and List as well as Update and Delete. A query returning no row can mean absence or entitlement filtering. With the access stage installed and the operation not marked anonymous, the handler asks the access provider for a `Target` decision without an entity. `Allowed` permits the operation's missing outcome. `Indeterminate` triggers a `Missing` decision with the canonical target and derived parent, when available. Anything other than an allowed final decision returns `PERMISSION_DENIED`. The provider can implement parent-read fallback there; the generic stage does not substitute Get permission for the active operation. The same policy guards `allow_missing` and instance custom methods. Anonymous exemptions skip access checks but do not themselves remove query entitlement policy.

## Extension points

- Add `IResourceListRequestAdvisor<TEntity,TSummary>` or `IResourceGetRequestAdvisor<TEntity,TDetail>` to shape the container.
- Add `IResourceGetAdvisor<TEntity,TDetail>` for post-load policy.
- Add a closed `IRequestPipelineAdvisor<...>` for the complete List or Get envelope.

## See also

- [Resource overview](overview.md)
- [Security](../security.md)
