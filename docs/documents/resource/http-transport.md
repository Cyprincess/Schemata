# HTTP Transport

`MapHttp()` activates Resource's MVC adapter for registered resources. The adapter maps standard and custom actions to routes and serializes their responses as JSON.

## Where the code lives

| Concern | Source |
| --- | --- |
| Standard controllers and routing | `src/Schemata.Resource.Http/ResourceController.cs`, `src/Schemata.Resource.Http/ResourceControllerConvention.cs`, `src/Schemata.Resource.Http/ResourceControllerFeatureProvider.cs` |
| Custom actions and List binding | `src/Schemata.Resource.Http/ResourceMethodController.cs`, `src/Schemata.Resource.Http/ResourceMethodControllerConvention.cs`, `src/Schemata.Resource.Http/ListRequestBindingMetadataProvider.cs` |
| JSON aliases, errors and links | `src/Schemata.Transport.Http/SchemataJsonTraits.cs`, `src/Schemata.Transport.Http/Extensions/ApplicationBuilderExtensions.cs`, `src/Schemata.Transport.Http/Linking/HttpLinkProjector.cs`, `src/Schemata.Common/Json/PolymorphicTypeResolver.cs` |

## Activation

Register the resources to expose. This configuration excerpt uses the [Student application](../../guides/getting-started.md):

```csharp
using Microsoft.AspNetCore.Builder;

// Inside the UseSchemata configuration callback:
schema.UseResource()
      .MapHttp()
      .Use<Student>();
```

The sealed resource registration supplies DTO types, allowed operations, authentication scheme and custom methods. Without an explicit endpoint selector, resource transport attributes apply; without either, all active transports are eligible. `Use<Student>(r => r.MapHttp())` explicitly selects HTTP for that registration. Repeated compatible registrations merge endpoint selections; an unrestricted registration makes the resource eligible for all active adapters. An empty operation whitelist suppresses generated standard actions without removing explicitly declared custom methods.

## Routing and method mapping

`ResourceControllerConvention` uses the canonical-name descriptor's collection path. Routes begin with `/v1/`, followed by a lowercased resource package segment if `[ResourcePackage]` is set. A flat collection can be `/v1/students`; a nested one can be `/v1/publishers/{publisher}/books`. `{name}` in the table is the leaf identifier, not a full `publishers/.../books/...` string. The adapter reconstructs the canonical target from the route.

| Method | Relative route | Request | Response |
| --- | --- | --- | --- |
| `GET` | `{collectionPath}` | `ListRequest` from the query, with `parent` derived from the route. A query `parent` cannot override it. | List result object, including the resource plural and paging fields. |
| `POST` | `{collectionPath}` | Bare `TRequest` JSON. Structural parent values from the route replace the corresponding body inputs. DTOs implementing `IValidation` accept `validate_only`. | Live Create with a detail returns `201` and a Get `Location` when the route is available. Preview with a detail returns `200` without `Location`. A result with no detail returns `204`. |
| `GET` | `{collectionPath}/{name}` | Route target, no body. | Bare `TDetail`. |
| `PATCH` | `{collectionPath}/{name}` | Bare `TRequest` JSON, including `update_mask`, `allow_missing` or `validate_only` when the DTO implements the corresponding trait. | `200` with bare `TDetail` for a live result or preview, including the current detail for an empty effective mask. A result with no detail returns `204`. |
| `DELETE` | `{collectionPath}/{name}` | Route target, optional `etag` and `allow_missing` query inputs, no body. | Soft-delete detail with `200` when present; otherwise `204`. |

Every action dispatches with the HTTP caller and request cancellation. Update uses a nonblank body `etag` first when `TRequest` implements `IFreshness`, then the `etag` query value, then `If-Match`. Delete uses query `etag` then `If-Match`. The controller treats the header as one tag string; it does not interpret lists, `*`, or strong comparison as specified by [RFC 9110 §13.1.1](https://www.rfc-editor.org/rfc/rfc9110#section-13.1.1). See [freshness and the database write guard](../../guides/concurrency-and-freshness.md).

`ListRequest` and derived types bind using snake_case query names. This binding convention does not apply to unrelated custom DTOs. See [List inputs and paging](filtering.md).

### Custom methods

The adapter synthesizes `ResourceMethodController<TEntity,TRequest,TResponse>` for each registered type combination and clones actions per verb. Instance actions use `{collectionPath}/{name}:{verb}`; collection actions use `{collectionPath}:{verb}`. `POST` binds a bare JSON body. Declaring `ResourceHttpMethod.Get` changes the action to `GET` with query binding. Route metadata supplies the verb even when several verbs share a controller. A nested collection action carries the route parent in its dispatcher envelope for authorization and binds it into supported request shapes (`IChild` or the built-in Purge request). See [Custom methods](custom-methods.md).

## Request and response wire format

For `PATCH`, `"update_mask": ""` is a present empty mask. Omitting `update_mask` or supplying JSON `null` uses merge semantics. A stale tag on an empty-mask request still returns `409` with `ABORTED` when freshness is active. See [update masks](update-pipeline.md#field-masks).

Default JSON options use snake_case properties and dictionary keys, kebab-case enum strings, string-encoded `long` values, and omit nulls. The Resource type-info modifier applies these aliases:

| CLR contract | JSON |
| --- | --- |
| `ICanonicalName.Name` | Hidden. |
| `ICanonicalName.CanonicalName` | `name`. |
| `IFreshness.EntityTag` | `etag`. |
| `IEntitiesResult<TEntity,TItem>.Entities` | Resource plural derived from `TEntity`, regardless of the summary DTO name. |

The standard controller writes `JsonResult` using the injected `JsonSerializerOptions`; application configuration can alter those options. For scheduling-backed output see [Built-in actions and operations](custom-methods.md#built-in-actions-and-operations).

## Error mapping

The shared HTTP exception handler serializes a `SchemataException` with its HTTP code and error details, using the request locale for localization. The default polymorphic resolver writes registered runtime detail types, including their `@type` and concrete fields. An unhandled exception that is not a `SchemataException` becomes `500`. Resource validation errors caught by the handler, including invalid masks, filter expressions and continuation tokens, use `422` with canonical `INVALID_ARGUMENT`. MVC can reject binding or malformed JSON before dispatch; that is distinct from resource validation. A generic advisor `Block` can yield not found or the operation's explicit empty outcome. Authorization advisors signal denial with `PERMISSION_DENIED` instead. See [Read Pipeline](read-pipeline.md#access-and-missing-targets).

## Semantic links

`ResourceLinkSemantics` derives links from the registered canonical target and List result. `HttpLinkProjector` emits only resolvable, enabled HTTP targets; domain contributors can add associations. The `Link` header supplements, rather than replaces, the body `name` and `next_page_token`. See [navigation and tokens](filtering.md#pagination).

The HTTP adapter serializes links using the [RFC 8288 Link format](https://www.rfc-editor.org/rfc/rfc8288#section-3). When present, `title` is quoted and `title*` uses unquoted UTF-8 [RFC 8187 ext-value syntax](https://www.rfc-editor.org/rfc/rfc8187#section-3.2.1). The shared serializer reserves `rev` and does not accept arbitrary extension parameters with that name.

## Extension points

- A hand-written controller named for the resource plural or `{Entity}Controller` suppresses synthesis of the standard controller. Map its routes explicitly; the generic convention targets only generated controller types.
- Add an MVC controller convention for application templates and filters. `[RateLimitPolicy("my-policy")]` adds rate-limit metadata.
- `WithAuthentication("scheme")` selects the transport scheme and registers authentication wraps; the resource-specific scheme takes precedence. `WithAuthorization()` separately installs coarse and handler-stage authorization.

## See also

- [gRPC transport](grpc-transport.md)
- [Resource API interactions and AIPs](aip-interactions.md)
