# Drivers

A source driver is the boundary between Insight's logical plan and a backend. It receives one
single-source `SubPlan`, lowers the parts it understands into the backend, streams string-keyed rows,
and returns a schema for those rows. `PlanExecutor` runs the stages the driver cannot own in the local
pipeline.

## Where the code lives

- `src/Schemata.Insight.Skeleton/Drivers/ISourceDriver.cs` and `ISourceResult.cs` define the driver contract.
- `src/Schemata.Insight.Foundation/Drivers/RepositoryDriver.cs` and `RepositorySource.cs` execute repository-bound queries.
- `src/Schemata.Insight.Foundation/Execution/PlanExecutor.cs` splits plans. `LocalPipelineExecutor.cs` and its stage partials execute the local suffix.
- `src/Schemata.Insight.Foundation/Materialization/PublicModel.cs` and `RowMaterializer.cs` define and materialize source fields.

## Driver contract

`AddSourceDriver<TDriver>(name)` registers a keyed `ISourceDriver`; the executor resolves it by
`SourceConfig.DriverName`. `ExecuteAsync` receives the source `SubPlan`, the original request, and
the principal. Return an `ISourceResult` that owns its async row stream and field schema and releases
resources on asynchronous disposal. Supply flat, snake_case row keys; the local executor wraps rows
under their source alias.

## Driver capabilities

| Flag      | Meaning                                     |
| --------- | ------------------------------------------- |
| `Filter`  | driver can apply `FilterNode`               |
| `Compute` | driver can apply `ComputeNode`              |
| `Project` | driver can apply `SelectionNode` fields     |
| `Order`   | driver can apply `OrderNode`                |
| `Group`   | driver can apply `GroupNode`                |
| `Limit`   | declared capability; the splitter keeps limit stages local |
| `Join`    | declared capability; the executor evaluates joins across sources locally |
| `Nested`  | driver can materialize child collections for local nested projection |

`DriverCapabilities.All` combines the flags. The splitter uses the advertised capabilities
subject to the execution barriers below.

## Pushable and local stages

`PlanExecutor` removes the top-level paging limit first. For a single source, it walks from the
source outward, pushing a contiguous prefix up to the first unsupported stage. Computed selections
and nested child pipelines run locally.

When a driver advertises `Nested`, the splitter also sends a nested-only selection in the pushed prefix
so the driver can materialize the child collection. A driver without `Nested` leaves the terminal
selection local and supplies a child collection in its raw parent rows when it supports nested data.

### Paging

When a single-source plan has no local stages, `SubPlan.Page` carries a `SourcePageRequest`. It
contains the offset, a take of the page size plus one lookahead row, and the requested total-size
mode. Its limit references the same source aliases as `SubPlan.Root`. An implicit selection of all
flat source fields does not require the driver to support projection. Apply the page after source
and row authorization and after the full `SubPlan.Root` has been evaluated.
The lookahead stays in the stream so Insight can decide whether another page exists.

A driver that applies this window returns `ISourceResult.Page` with a `SourcePage`, even when the
total is unavailable or the mode requests none. Insight uses that signal to avoid applying the
offset a second time. The total, when supplied, describes the complete authorized result before
paging. Insight omits it from the response in `TotalSizeMode.None`.
A driver that cannot apply the window safely returns `Page = null`
and streams the final rows without the requested offset or take. Insight then applies the page to
that stream. Drivers receive no page request for multi-source execution, local stages, or unpaged
materialization.

## Local pipeline

`LocalPipelineExecutor` works over alias-nested dictionaries:

```text
{ "s": { "full_name": "Ada", "age": 36 } }
```

It supports filter, compute, group, order, limit, selection, and join stages. Computed values and group
aggregates become root scalar keys. Terminal selection flattens the response shape.

Local `Min` and `Max` use `IComparable` for values of the same comparable CLR type and convert
mixed numeric values to `double` for comparison. `Sum` and `Avg` also operate on values converted
to `double`, so those aggregates do not preserve decimal or large-integer precision.

Joins evaluate a compiled predicate over each candidate pair. When the compiler implements
`IEquiJoinKeyProvider` and supplies compatible qualified equality keys, the executor can index
the buffered side to narrow the candidates. It evaluates the predicate even for indexed candidates,
and falls back to scanning candidates when indexing is unsuitable. Both inputs are subject to the
join language's [scan limit](planning.md#bounded-execution-and-continuation).

Filter predicates, Compute expressions, computed selections, and join predicates retrieve delegates
from `src/Schemata.Expressions.Skeleton/ExpressionCache.cs`. The bounded cache keys on the returned
lambda instance, not expression text. Built-in compilers can return the same cached lambda for
repeated input. That avoids delegate compilation on a cache hit; a fresh lambda, eviction, or a
concurrent miss can still cause compilation. The cache stores executable delegates, not source rows
or access decisions.

## Repository driver

`RepositoryDriver` is the built-in driver for Schemata repositories. Sources register it with the keyed
name `RepositoryDriver.DriverName`, whose value is `"repository"`:

[Register a repository source](../../guides/insight.md#enable-insight) for a minimal configuration.

`AddRepositorySource<TEntity, TPublic>(name, projection)` registers a keyed
`RepositorySource<TEntity, TPublic>` under `name` and stores `Params["binding"] = name`. At execution
time the driver resolves the binding back to the closed `RepositorySource<TEntity, TPublic>` through
`GetKeyedService<RepositorySource>(binding)` rather than scanning `ICanonicalName` types or matching
`ResourceNameDescriptor.ForType(type).Collection` against a string. Each source's `TPublic`
properties are the field set the public-shape validator, filter pushdown, ordering, and row
materializer see. `TEntity` still backs the repository query and entitlement check.

### Capabilities

`RepositoryDriver.Capabilities` includes:

- `Filter`
- `Project`
- `Order`
- `Nested`

It does not report `Compute`, `Group`, `Limit`, or `Join`; those stages can span heterogeneous
providers or need local execution. The supplied projection selects navigation collections into
declared public child models for the local nested selection pipeline.

### Query lowering

For each source, the closed repository binding supplies a projected query to
`IRepository<TEntity>.ListAsync<TPublic>`:

1. `InsightSecurityGate.AuthorizeAsync<TEntity>` obtains entity row entitlement.
2. The entity query applies entitlement with `Where`, then the registered `Select` projection.
3. Prepared filters and ordering run against `TPublic` in the backend query.
4. If every filter was prepared, an optional page can run against that authorized and filtered
   query. The driver obtains requested totals before applying the offset and take.
5. When a filter has a residual, the driver reads the backend candidates within the scan cap and
   applies the residual before returning rows for local paging.
6. `RowMaterializer` recursively converts only declared public members into rows.

### Nested selections

A nested `SelectionSpec` produces child rows from the public shape, not from the entity navigation
graph. The projection supplies the child collection as a list of public-shaped values. The
[federated query recipe](../../cookbook/federated-query.md#step-6-query-nested-order-details) shows a nested selection.

`RepositorySource<TEntity, TPublic>` supplies the registered projection to
`IRepository<TEntity>.ListAsync<TPublic>`. `RowMaterializer` converts the declared public child
collection into snake_case dictionaries before local evaluation. A present null collection becomes
an empty list; an absent collection is an error, and a non-collection value raises `INVALID_ARGUMENT`.
Ordinary map-valued fields support key access, but a map is not itself a nested collection selection.
Custom drivers may supply CLR child values; repository-backed rows remain restricted to their
registered declared public types throughout nested evaluation.

### Schema materialization

`SchemaBuilder` describes selected public properties through `InsightValueModel`. It preserves
distinct kinds for values such as `Guid`, `Decimal`, `UInt64`, and `DateTimeOffset`. Expression-derived
values without a known scalar kind use `FieldType.Dynamic`; see the [wire value table](transports.md#dynamic-value-table).

### Multi-source schema

Multi-source plans run their joins and terminal selection locally. `PlanExecutor` rebuilds the response
schema from that local selection output rather than returning a driver schema, preserving selected
field aliases, computed fields, and nested descriptors.

## Public shape contract

`PublicModel` caches the field map for a CLR type under snake_case names. It admits instance
properties with public getters and excludes indexers and `[JsonIgnore]` properties. Use the
registered public projection, rather than the entity type, when choosing query fields.

The public type appears as the row type in every query path that the driver exposes:

| Path | Public-type member used |
| --- | --- |
| Filter pushdown | `IExpressionCompiler.Compile<TPublic, bool>` against the projected row |
| Filter residual | `Func<TPublic, bool>` evaluated after materialization |
| Order compiler | `IOrderCompiler.CompileOrder<TPublic>` against the projected row |
| Nested push | `SchemaBuilder.For(typeof(TPublic), …)` and `RowMaterializer.ToRow` over projected rows |
| Public-shape validation | `PublicModel.For(typeof(TPublic)).Declares(name)` for every referenced path |
| Schema output | `SchemaBuilder.For(typeof(TPublic), …)` selecting properties from `TPublic` |

A reference to a property that exists on `TEntity` but is not projected into `TPublic` fails
validation with reason `INVALID_ARGUMENT`. Reference a property on `TPublic` (or extend the
projection) instead of switching back to the entity type.

### Expression reference providers

`PublicPlanValidator` resolves the public shape of sources with known row models. It uses the
language's keyed `IExpressionReferenceProvider` to analyze both references and the result shape
of each expression.

`References` enumerates the source-rooted accesses the expression reads; each `ExpressionReference`
carries the dotted path, whether it is dynamic, whether it may be a literal, and whether the path is
repeated. `Result` carries the structural provenance of the expression's value through the
`ExpressionShape` hierarchy (`Scalar`, `Null`, `MapValues`, `Reference`, `Sequence`, `Map`,
`Alternatives`).

`PublicPlanValidator.Analyze` resolves the provider through
`GetKeyedService<IExpressionReferenceProvider>(expression.Language)` and rejects languages that do
not provide one. The validator then walks `analysis.References` to confirm every path resolves
against the source's public shape, and binds `analysis.Result` to the plan environment so the
computed selection can use the expression's structural shape.

Built-in reference providers:

| Language | Type | Returns |
| --- | --- | --- |
| `aip` | `AipReferenceProvider` | `ExpressionReferences(references, Scalar)` |
| `cel` | `CelReferenceProvider` | `ExpressionReferences(references, result)` where `result` is the structural provenance computed by visiting the CEL node |

A custom language registers a reference provider alongside its compiler and pushdown planner so the
public-shape validator can run against the language's expressions.

## Extension points

1. Choose a stable driver name.
2. Implement `ISourceDriver` and return the operators your backend can lower through `Capabilities`.
3. Validate required `SourceConfig.Params` values at the start of `ExecuteAsync`.
4. Run source access checks before opening the backend connection.
5. Lower the `SubPlan.Root` stages your driver accepts.
6. Return rows with string keys and a `FieldDescriptor` schema.
7. Register the driver with `AddSourceDriver<TDriver>(name)` and configure the source with `AddSource(source, name, parameters)`.

A custom driver can reject unsupported nodes with `InsightValidationException` and reason
`UNIMPLEMENTED`. Use `INVALID_ARGUMENT` for malformed source parameters.

## See also

- [Overview](overview.md) — catalog, driver, and security model
- [Planning](planning.md) — plan nodes and validation rules
- [Transports](transports.md) — how driver errors surface over HTTP and gRPC
