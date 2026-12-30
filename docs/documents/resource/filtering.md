# Filtering

Resource List applies request advisor predicates, parent scope, an optional filter, ordering, and paging. HTTP and gRPC dispatch the same `ListRequest`; their bindings are described in [HTTP Transport](http-transport.md) and [gRPC Transport](grpc-transport.md).

## Where the code lives

| Concern | Source |
| --- | --- |
| Query, size policy and key ordering | `src/Schemata.Resource.Foundation/ResourceOperationHandler.List.cs`, `src/Schemata.Resource.Foundation/ResourceOperationHandler.cs`, `src/Schemata.Resource.Foundation/KeyOrdering.cs` |
| Expression selection, ordering and residual paging | `src/Schemata.Expressions.Skeleton/ExpressionLanguageResolver.cs`, `src/Schemata.Expressions.Order/OrderCompiler.cs`, `src/Schemata.Expressions.Skeleton/ResidualPage.cs` |
| Token encoding and caller binding | `src/Schemata.Resource.Foundation/Models/PageToken.cs`, `src/Schemata.Common/ProtectedContinuation.cs`, `src/Schemata.Common/ProtectedContinuationCaller.cs` |
| Paging links | `src/Schemata.Resource.Foundation/Linking/ResourceLinkPolicy.cs`, `src/Schemata.Core/Linking/ResourceLinkSemantics.cs` |

## Enabling languages

Enable filter languages on the Resource builder. This excerpt belongs in the host's `UseSchemata` callback before its resource registrations:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Order;
using Schemata.Expressions.Skeleton;

schema.UseResource()
      .UseAip(entry => entry.Filtering = FilteringMode.Residual)
      .UseCel()
      .UseOrdering();
```

The first enabled language supplies the default. A nonblank `filter` resolves the explicit `language` or that default. Unknown or disabled languages return a field violation. `order_by` is independent and requires `UseOrdering()` or an `IOrderCompiler` registration.

## Filter and order semantics

`UseAip()` provides [AIP-160](https://google.aip.dev/160)-style expressions. A filter such as `age >= 18 AND full_name:"Ali"` combines comparison and substring matching. `field:*` checks presence, not a string glob. For grammar, typed literals, and string semantics see [AIP Expressions](../expressions/aip.md). `UseCel()` adds [CEL expressions](../expressions/cel.md) as a separate language.

The effective mode comes from the language descriptor, module profile and entry. Any explicit `Strict` wins over `Residual`; the all-default result is strict. Strict List rejects a filter unless the active [repository provider](../repository/providers.md) prepares the entire predicate for equivalent native selection. Fully prepared filters run in the repository without a residual scan limit.

In residual mode, the keyed planner can identify a native candidate. List uses that candidate only if the repository prepares the combined predicate; otherwise it evaluates the original predicate locally. The handler applies the residual to the scoped candidates before paging and exact counting. The effective `MaxResidualScanRows` bounds the candidate scan (10,000 by default). If the cap is exceeded before the required page or exact count is known, the handler returns `FAILED_PRECONDITION` (HTTP `412`, gRPC `FailedPrecondition`).

`order_by` accepts the [AIP-132 ordering convention](https://google.aip.dev/132#ordering): comma-separated fields, ascending by default, with `desc` for descending. The compiler accepts `asc` and case-insensitive direction tokens as extensions. `KeyOrdering<TEntity>` appends repository keys as tie-breakers, falling back to the leaf name when keys are unavailable. Without `order_by`, those keys or the leaf name supply the order. With `[ReadAcross]`, cross-parent ordering is best effort across calls; offset pagination does not hold a snapshot or prevent changes in results when rows are mutated.

Parser and compiler failures and strict-mode predicate rejection produce field violations on `filter`, `language`, or `order_by` with reason `INVALID_FILTER` or `INVALID_ORDER_BY`. The resulting `ValidationException` maps to HTTP `422` and gRPC `InvalidArgument`. See the [AIP-160 comparison](aip-interactions.md) for the language's validation and traversal limits.

## Pagination

| Input | Behavior |
| --- | --- |
| Initial `page_size` | Omission or zero selects the effective default (25 built in). Oversize values clamp to the effective maximum (100 built in); a negative value is invalid. |
| Continuation `page_size` | Omission retains the previous effective size, subject to the current maximum. Explicit zero selects the current default; a positive value takes effect from the previous page's end, subject to the maximum. |
| `skip` | A row count added to the initial or continuation offset. Negative effective offsets clamp to zero. Overflow fails validation. Omit it on subsequent pages unless intentionally moving the offset. |
| `page_token` | Supply the previous `next_page_token` verbatim. Keep `parent`, `filter`, `language`, `order_by` and `show_deleted` unchanged, including omitted versus explicitly supplied values. |

`ResourceAttribute.DefaultPageSize` and `MaxPageSize` override the corresponding `SchemataResourceOptions` values when nonzero. The effective policy must satisfy `0 < default <= maximum < int.MaxValue` to leave room for one look-ahead row. A misconfigured policy fails the call. Page advancement uses actual source rows, after residual filtering when enabled, before summary mapping.

### Continuation scope

`PageToken` writes internal JSON through Brotli, then uses ASP.NET Core Data Protection and URL-safe Base64 under `Schemata.Resource.Foundation.PageToken`. It records the effective page size and offset and binds the five query values above plus the caller's authentication identity. The caller key uses the authenticated identity's authentication type and identifier claim (or identity name); anonymous callers share the anonymous binding. A token is not an authorization credential. Access and entitlements still apply to each read.

The token binds the originating resource collection and has no explicit expiration. Treat it as opaque and reuse it only with that collection and the same request scope. Hosts that accept each other's tokens need compatible Data Protection providers, a persistent shared key ring and a matching application discriminator.

Token parsing rejects negative stored offsets, malformed encoding, invalid protection and malformed compressed or JSON payloads. A collection, caller or scope mismatch returns the same `INVALID_PAGE_TOKEN` validation violation on `page_token`.

### Counts and navigation

| `TotalSizeMode` | Count before paging |
| --- | --- |
| `Default` / `Exact` | Resolve the global setting unless the resource specifies a mode. The ultimate default is exact. With a residual filter, count only local matches. |
| `Estimated` | Use `EstimateCountAsync` on the scoped filtered query. Omit the total if no estimate is available or a residual filter is active; do not fall back to exact counting. |
| `None` | Skip count and estimation; omit the total. |

A nonnegative estimate above `int.MaxValue` is capped; a negative estimate fails the request. Matching counts can change during pagination. Backend queries and residual scans use one actual look-ahead match for `next_page_token`, so a missing, zero, or low estimate never decides whether a next page exists. Follow the token until it is absent or empty, even if a page contains fewer mapped summaries than expected. Provider estimation can require opt-in; see [Repository Providers](../repository/providers.md).

Semantic paging links use the same protection boundary as the active resource invocation. `next` uses the returned token. `first` and `prev` reinterpret the incoming token's offset and size; `last` uses an available token basis and positive total, and is suppressed for estimated totals. Generated navigation removes explicit `skip` and `page_size` parameters, leaving the link token to carry the size and position. If a client changed size or offset on a continuation, prefer the response token for forward navigation.

## Query scoping

`ResourceRequestContainer<TEntity>` composes advisor and parent predicates with filter and order, then appends `Skip` and `Take` for provider paging. List applies `QueryOptions(IgnoreSoftDelete: request.ShowDeleted is true)` to count, estimate and row queries. This affects soft-delete visibility, not ownership or entitlement predicates.

## Extension points

- Implement `IResourceListRequestAdvisor<TEntity,TSummary>` to apply domain predicates before filtering.
- Register an `IExpressionCompiler` for a new language and an `IExpressionPushdownPlanner` if that language can divide backend-safe from local work.
- See [predicate preparation](../repository/providers.md) for the optional native-query capability for custom repositories.
- [Purge](custom-methods.md#built-in-actions-and-operations) uses the same preparation contract and always requires native selection for a filter other than `*`.

## See also

- [Read pipeline](read-pipeline.md)
- [Filtering and pagination guide](../../guides/filtering-and-pagination.md)
