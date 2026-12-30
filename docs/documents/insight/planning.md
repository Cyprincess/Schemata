# Planning

`InsightPlanBuilder` turns a `QueryInsightRequest` into a logical `PlanNode` tree. The builder resolves
source names, folds joins, applies the ordered transformation pipeline, compiles expression slots, adds
a terminal selection, and wraps the plan in a top-level `LimitNode` for request paging.

## Where the code lives

- `src/Schemata.Insight.Foundation/Planning/InsightPlanBuilder.cs` and `PublicPlanValidator.cs` build and validate plans.
- `src/Schemata.Insight.Foundation/InsightLanguagePolicy.cs` resolves expression admission and scan limits.
- `src/Schemata.Insight.Foundation/Execution/PlanExecutor.cs` executes plans; `InsightPageToken.cs` binds continuations.

## Build order

`BuildAsync` runs in this order:

1. Reject requests with no sources.
2. Resolve each `SourceBinding.Name` through the registered `IInsightSourceCatalog` instances.
3. Create one `SourceNode` per request alias.
4. Fold `JoinSpec` entries into `JoinNode` trees.
5. Apply top-level transformations in request order.
6. Build terminal `SelectionItem` entries from `SelectionSpec`.
7. Validate the complete public field contract, then return `LimitNode(selection, request.Skip, request.PageSize)`.

Each node carries `SourceSet`, the aliases referenced by its subtree. `PlanExecutor` uses it to choose
single-source driver execution or multi-source local execution.

Repository sources explicitly bind an entity to a public query type and projection. The validator
derives admitted fields from that public type, recursively excluding `JsonIgnore` members. It checks
selection, filtering, ordering, joins, grouping, aggregation, computed aliases and nested pipelines
before source execution. Both execution entry points validate plans again after plan advisors have
run. `MaterializeAsync` can skip the driver's built-in source security through its explicit
`enforceSecurity` argument; public field validation still runs. Language-owned
`IExpressionReferenceProvider` analysis records source references and the shape of computed outputs.

## Source nodes

`SourceNode(string Alias, SourceConfig Config)` is a leaf. `Alias` is the request alias (`s`, `b`,
`p`), and `Config` is the catalog result that names the driver and its parameters.

Unknown source names throw `InsightValidationException` with reason `UNKNOWN_SOURCE_NAME` and metadata
`name`.

## Join nodes

`JoinNode(PlanNode Left, PlanNode Right, JoinKind Kind, ParsedExpression On)` combines two source
subtrees. The join predicate is parsed as `ExpressionKind.Predicate` against the merged alias-nested row.
A two-source request looks like this:

```json
{
  "sources": [
    { "alias": "b", "name": "buyers" },
    { "alias": "p", "name": "purchases" }
  ],
  "joins": [
    {
      "left": "b",
      "right": "p",
      "kind": "inner",
      "on": { "source": "b.id == p.buyer_id", "language": "cel" }
    }
  ]
}
```

Validation rules:

| Rejection                                            | Reason             |
| ---------------------------------------------------- | ------------------ |
| `JoinKind.Unspecified`                               | `INVALID_ARGUMENT` |
| unknown join alias                                   | `INVALID_ARGUMENT` |
| joining aliases that are already in the same subtree | `INVALID_ARGUMENT` |
| unconnected sources after all joins fold             | `INVALID_ARGUMENT` |

## Transformation pipeline

Each item in `transformations` sets exactly one operation: `filter`, `compute`, `group_by`,
`order_by`, `top`, or `skip`. The planner applies items in array order, including inside nested
selections. Empty items and items with multiple operations return `INVALID_ARGUMENT`. Supply the
operation's value directly. The request model accepts only the shapes below.

## Filter nodes

`TransformationSpec.Filter` holds an `InsightExpression` with a nonblank `source` and an optional
`language`. The planner parses it as `ExpressionKind.Predicate` for `FilterNode(Input, Predicate)`:

```json
{ "filter": { "source": "age > 20" } }
```

A repository source asks its active repository to prepare the compiled filter against the registered
projection. It executes the returned predicate when the whole filter is prepared. Strict mode rejects
an unprepared filter. When residual evaluation is enabled, the planner may identify candidates for
native execution. If the combined candidate cannot be prepared, the source evaluates the original
filter locally within the scan limit. Multi-source filters run locally over alias-nested dictionaries.

## Compute nodes

`TransformationSpec.Compute` takes a nonempty array of `ComputedFieldSpec` values. Each field
requires an alias and an expression with a nonblank source. `ComputeNode(Input, Fields)` stores
the result of each `ExpressionKind.Value` expression under its alias:

```json
{
  "compute": [
    {
      "alias": "age_next_year",
      "expression": { "source": "double(s.age) + 1.0", "language": "cel" }
    }
  ]
}
```

Value slots require an `ExpressionLanguageDescriptor` for the resolved language with `SupportsValues`.
A missing or non-value-capable descriptor throws `EXPRESSION_LANGUAGE_NOT_VALUE_CAPABLE`.

## Group nodes

`GroupNode(Input, Keys, Aggregations)` comes from `TransformationSpec.GroupBy`. Both lists
default to empty. Omit `keys` to group all input rows together or omit `aggregations` to return
the group keys alone. Keys and aggregation aliases must be nonblank. The planner rejects missing
or unknown functions before reading rows. Each aggregation takes a field path; `count` can
use `*` to count rows:

```json
{
  "group_by": {
    "keys": ["p.status"],
    "aggregations": [
      { "field": "p.amount", "function": "sum", "alias": "paid_total" }
    ]
  }
}
```

The local executor groups by resolved key values, writes group keys under their last path segment, and
supports `Sum`, `Avg`, `Min`, `Max`, `Count`, and `CountDistinct`.

## Order nodes

`order_by` takes a comma-separated string of field paths in priority order. Each path defaults
to ascending order and accepts `asc` or `desc`. Here `full_name` breaks ties on age:

```json
{ "order_by": "s.age desc, s.full_name" }
```

`InsightPlanBuilder` calls `IOrderCompiler.Parse` once per stage, independently of the expression
language. An empty key list or an invalid direction returns `INVALID_ARGUMENT`. `OrderNode(Input, Keys)`
retains the qualified paths for public field validation and local execution. Repository sources
pass the same keys and the source alias to the [order compiler](../expressions/overview.md#compiler-and-planner-contracts).

A bare repository key names a public field even when it matches the source alias. Only a matching
prefix on a longer path qualifies the row. For a single sort, list the primary key first. If the
pipeline sorts the rows again, the later sort takes priority and the earlier sort breaks ties.

## Limit nodes

`LimitNode(Input, Skip, Take)` has two roles:

| Location                  | Source                                    | Behavior                                                     |
| ------------------------- | ----------------------------------------- | ------------------------------------------------------------ |
| top-level root            | `QueryInsightRequest.Skip` and `PageSize` | always added by `BuildAsync`                                 |
| nested selection pipeline | `TransformationSpec.Top` or `.Skip`       | one limit per stage in `SelectionSpec.Transformations` |

Nested limits take nonnegative integers. `{ "skip": 0 }` keeps all rows and `{ "top": 0 }`
returns none. Applying `{ "skip": 1 }` then `{ "top": 2 }` takes the second and third rows;
reversing those stages leaves only the second. Negative limits return `INVALID_ARGUMENT`.

Valid `top` or `skip` operations in the root `transformations` array return `UNIMPLEMENTED`.
Use the request's `page_size`, `skip`, and `page_token` for root paging.

## Selection nodes

`SelectionNode(Input, Items)` projects the final row shape. An empty `Selections` list means every
field from the source row is returned. A flat field selection records `SelectionKind.Field` and the
field path:

```json
{ "field": "s.full_name", "alias": "full_name" }
```

A computed selection records `SelectionKind.Expression` and must provide an alias:

```json
{
  "expression": { "source": "double(s.age) * 2", "language": "cel" },
  "alias": "age_score"
}
```

A flat selection with local transformations is rejected because local child transformations only make
sense for nested lists.

## Nested selections

A nested `SelectionSpec` has `Field`, child `Selections`, and optional local child `Transformations`.
The builder creates a child `SourceNode` whose `SourceConfig.Params` copy the parent config and add
`"navigation"` with the final navigation segment:

```json
{
  "field": "c.orders",
  "alias": "recent_paid_orders",
  "transformations": [
    { "filter": { "source": "o.status = 'paid'" } },
    { "order_by": "o.placed desc, o.number" },
    { "top": 2 }
  ],
  "selections": [
    { "field": "o.number", "alias": "number" },
    {
      "expression": { "source": "double(o.amount) * 1.1", "language": "cel" },
      "alias": "total"
    }
  ]
}
```

Child alias selection follows this rule:

1. If a child field has a dotted prefix, that prefix becomes the child alias (`o` above).
2. Otherwise the last segment of the nested field becomes the child alias (`orders`).

`ParentConfig` requires either an explicit source alias in the nested field (`c.orders`) or exactly one
source in the request.

## Expression language resolution

Every `InsightExpression` has source text and an optional language. `InsightPlanBuilder.Parse` resolves
language in this order:

1. `InsightExpression.Language`
2. `QueryInsightRequest.Language`
3. The first enabled language in `SchemataInsightOptions.Expressions.Languages`

The requested language must be enabled in the module's `Expressions` profile. The profile and its
per-language entries supply filtering-mode and residual-scan overrides through the shared
`ExpressionLanguageResolver`.

The resolved language must have a keyed `IExpressionCompiler`. Missing compilers throw
`UNKNOWN_EXPRESSION_LANGUAGE` with metadata `language`. Parser failures from `ExpressionException` or
`ArgumentException` throw `INVALID_EXPRESSION`.

## Predicate vs value slots

| Slot                                | Kind        |
| ----------------------------------- | ----------- |
| `TransformationSpec.Filter`         | `Predicate` |
| `JoinSpec.On`                       | `Predicate` |
| `ComputedFieldSpec.Expression`      | `Value`     |
| computed `SelectionSpec.Expression` | `Value`     |

Predicate slots compile to boolean tests. Value slots compile to scalar values and require a
value-capable language descriptor.

## Bounded execution and continuation

The effective `MaxResidualScanRows` from `SchemataInsightOptions.Expressions` bounds residual
execution and local materialization. A fully evaluated source stream has no residual scan cap,
whether its driver applies the page or leaves paging to Insight. Repository residuals count every
backend row before testing the predicate, including nonmatches.
A local single-source stage chain uses the strictest cap of its local expression languages, or the
module cap if no stage supplies a language. A local join caps both inputs using its predicate
language's effective cap. These policies are resolved in `InsightLanguagePolicy.cs` and applied by
`Execution/PlanExecutor.cs`, `Execution/LocalPipelineExecutor.cs` and `Drivers/RepositorySource.cs`.
An overflowing scan reads at most the configured cap plus one row, then disposes the source enumerator
and reports `INVALID_ARGUMENT` with reason `INSIGHT_SCAN_LIMIT_EXCEEDED`.

Group keys compare public values structurally. Scalar type and value both participate; null, NUL
strings, separator-containing strings and numeric/string values form distinct groups. Lists compare
ordered members, byte arrays compare bytes, and string-keyed maps compare their entries independently
of insertion order. Grouping uses equality as well as hashes, so hash collisions preserve distinct
groups. These boundaries live in `Drivers/RepositorySource.cs` and `Execution/LocalPipelineExecutor.*`
under `src/Schemata.Insight.Foundation/`.

For a single source, the executor offers [driver paging](drivers.md#paging) only when the splitter
finds no local stages. A repository source that discovers a residual declines the window. Paging
and exact totals use the rows that remain after all filters.

### Continuation tokens

`PlanExecutor` defaults absent or zero page sizes to 25, clamps sizes above 100, and rejects
negative sizes. The opaque token binds the sources, joins, transformations, selections, request
language, normalized initial skip, configured total-size mode and expression profile, and caller.
Send it unchanged as `page_token` with the same query inputs. You can change the page size;
the token restores the offset without adding a new `skip` or freezing the source data.

`ProtectedContinuationCaller` in `src/Schemata.Common/ProtectedContinuationCaller.cs` binds the
default identity's authentication type and the first usable identifier in this order: name-identifier
claim, `sub`, then `Identity.Name` with its claim type. Anonymous callers share an anonymous
binding. An authenticated caller without a usable identifier can receive a terminal page but cannot
issue or resume a continuation.

`src/Schemata.Common/ProtectedContinuation.cs` compresses the internal JSON, protects it with
DataProtection, then encodes it as a URL-safe string. The Insight service registration calls
`AddDataProtection()`. Resumption requires a compatible protector and key ring. For requests that
can land on different hosts, configure the same application discriminator and shared persistent keys.
Token validation precedes driver execution; invalid binding, corrupt input, and invalid or
overflowing offsets return `INVALID_ARGUMENT`. Each accepted page re-executes the plan and its
source policy. Tokens have no explicit expiry or single-use tracking, so the same token can be
submitted again in the same context.

`MaterializeAsync`, used by Report, strips the top-level paging limit and does not decode page tokens.
Nested limits still apply.

## Validation reasons

| Reason                                  | Raised when                                                                                    |
| --------------------------------------- | ---------------------------------------------------------------------------------------------- |
| `UNKNOWN_SOURCE_NAME`                   | no catalog resolves a source name, or `RepositoryDriver` cannot resolve the binding name to a registered `RepositorySource` |
| `UNKNOWN_EXPRESSION_LANGUAGE`           | no keyed `IExpressionCompiler` exists for the resolved language                                |
| `INVALID_EXPRESSION`                    | expression parsing fails                                                                       |
| `INVALID_ARGUMENT`                      | malformed source aliases, joins, selections, order syntax, page token, or transformation shape |
| `UNIMPLEMENTED`                         | no driver is registered for the source, or the requested plan shape is unsupported             |
| `EXPRESSION_LANGUAGE_NOT_VALUE_CAPABLE` | a value expression uses a predicate-only language                                              |

`InsightValidationException(reason, resourceKey, metadata, innerException)` carries canonical
`Code`/`Status` and an `ErrorInfo` with the Insight reason, `schemata.insight` domain and structured
metadata. The resource key supplies the invariant and localized message template; descriptions
from expression failures remain in the inner diagnostic cause. HTTP and gRPC use the shared
exception boundary. See [Transports](transports.md#dynamic-value-table) for schema-guided dynamic
value encodings.

## See also

- [Overview](overview.md) — startup and the wire model
- [Drivers](drivers.md) — pushdown and residual execution
- [Transports](transports.md) — error translation at HTTP and gRPC edges
