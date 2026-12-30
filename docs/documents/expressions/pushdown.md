# Pushdown and residual evaluation

A pushdown plan splits a filter into a predicate the backend can apply and a residual evaluated locally. A safe split limits the backend result to a superset of the matches without excluding anything the original filter accepts.

## Where the code lives

| Concern | Source |
| --- | --- |
| Planning contracts | `src/Schemata.Expressions.Skeleton/IExpressionPushdownPlanner.cs`, `src/Schemata.Expressions.Skeleton/ExpressionCapabilities.cs`, `src/Schemata.Expressions.Skeleton/ExpressionPushdownPlan.cs` |
| Repository capability | [Predicate preparation](../repository/providers.md#predicate-preparation) |
| Built-in planners | `src/Schemata.Expressions.Aip/AipPushdownPlanner.cs`, `src/Schemata.Expressions.Cel/CelPushdownPlanner.cs` |
| Resource execution | `src/Schemata.Resource.Foundation/ResourceOperationHandler.List.cs` |
| Scan and limit | `src/Schemata.Expressions.Skeleton/ResidualPage.cs`, `src/Schemata.Expressions.Skeleton/ExpressionLanguageResolver.cs` |

## Split contract

`IExpressionPushdownPlanner.Plan(tree, capabilities, elementType)` returns nullable `Pushed` and `Residual` trees. A missing `Pushed` means the backend query keeps the original candidates; a missing `Residual` means no local predicate is needed. If both are present, applying them in sequence must match the original predicate. Split safe conjuncts independently, but keep a disjunction together unless the backend can preserve every branch.

Resource List first asks the selected repository to prepare the compiled predicate. `Strict` rejects
a predicate that the repository cannot prepare. In `Residual` mode, the planner can use accepted
conjuncts to narrow the candidates. Resource prepares the combined pushed predicate before applying
it and evaluates the residual locally. If the planner is absent or preparation of the combined
predicate fails, Resource keeps the original local predicate. A rejected disjunction or negation
stays together.

## AIP planner

The planner separates top-level conjunctions formed by `AND` or juxtaposition. It admits flat-field restrictions based on flags: a bare test needs `Presence`, `:` needs `Presence` and `Membership`, and comparisons need `Comparison` with `Wildcard` for equality or inequality against a wildcard token. Navigation chains and function calls stay local. Negation and disjunction need `Logical` and pushable children; a compound conjunction stays residual when `Logical` is disabled.

## CEL planner

The planner separates top-level `&&` when `Logical` is enabled; otherwise it considers the expression as a whole. It admits constants and flat identifiers and applies these additional rules:

| Construct | Pushdown condition |
| --- | --- |
| Comparison | `Comparison`, pushable operands, and a flat field in the expression. List and map equality, including equality of collection-typed fields, stays residual. |
| Logical operators | `Logical` and pushable operands. |
| `/`, `%` | `Arithmetic`, pushable operands, and a flat field in the expression. Checked binary `+`, `-`, and `*` stay residual. |
| Unary `-`, `in` | The matching `Arithmetic` or `Membership` flag and pushable operands. |
| `has(identifier)` | `Presence`. |
| `contains`, `startsWith`, `endsWith` | `StringMatch`, a flat identifier receiver, and pushable arguments. |
| Navigation, indexing, macros, regular expressions, conditionals, list and map literals | Residual. |

The typed CEL compiler emits ordinary LINQ nodes for operations that need no local evaluation logic. List membership uses structural CEL equality and can require local evaluation, as can arithmetic that may overflow or divide by zero. An expression whose result depends on CEL error masking stays local unless the provider can preserve that behavior. The planner's capability flags identify candidates; they do not guarantee native translation or equivalent evaluation.

Both planners annotate partial outputs with distinct `Source` values for diagnostics. Compile-cache identity comes from the actual tree structure, not those annotations.

## Residual paging

When a residual is present, Resource List streams the ordered backend superset without taking a backend page. The scanner skips the requested number of *matching* rows and collects up to the page size. One extra passing row determines whether the response has a next page. Exact totals scan the rest of the superset; without an exact total the scanner stops once it finds the look-ahead or exhausts the source. Residual pages do not report an estimated total.

The limit counts candidates, not matches. If another candidate would exceed the configured cap, `ResidualPage.ScanAsync` throws `ResidualScanLimitExceededException`; Resource maps that to `FailedPreconditionException` rather than returning a partial page. See the [language profile rules](overview.md#language-profiles) for the scan limit default and precedence.

Insight also applies residual predicates before offset, lookahead, and exact totals. Its drivers
may apply the outer page only after the full selection can be evaluated; see
[Insight driver paging](../insight/drivers.md#paging).

## Extension points

Register a custom planner under the same key as the language compiler. Use the actual element type and supported provider behavior when deciding what can push. Treat null handling, string collation, checked arithmetic, and evaluation errors as part of the language contract. Leave uncertain expressions local and account for the resulting scan cost.

## See also

- [Expressions overview](overview.md)
- [AIP filtering and ordering](aip.md)
- [CEL expressions](cel.md)
- [Custom language contract](custom-language.md)
- [Resource filtering](../resource/filtering.md)
