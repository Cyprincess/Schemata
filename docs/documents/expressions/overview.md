# Expressions overview

Expression languages turn filter text into typed LINQ expressions. Modules select languages through a profile and decide whether to evaluate a filter in the repository query or split it for local evaluation. Ordering uses an independent compiler.

## Where the code lives

| Package | Source |
| --- | --- |
| `Schemata.Expressions.Skeleton` | `src/Schemata.Expressions.Skeleton/IExpressionCompiler.cs`, `ExpressionLanguageResolver.cs`, `IExpressionReferenceProvider.cs`, `ExpressionCache.cs`, `ResidualPage.cs` |
| `Schemata.Expressions.Aip` | `src/Schemata.Expressions.Aip/AipParser.cs`, `AipCompiler.cs`, `AipCompileVisitor.cs`, `AipPushdownPlanner.cs`, `AipReferenceProvider.cs` |
| `Schemata.Expressions.Cel` | `src/Schemata.Expressions.Cel/CelParser.cs`, `CelCompiler.cs`, `CelValues.cs`, `CelPushdownPlanner.cs`, `CelReferenceProvider.cs` |
| `Schemata.Expressions.Order` | `src/Schemata.Expressions.Order/OrderCompiler.cs`, `ServiceCollectionExtensions.cs` |

## Compiler and planner contracts

`IExpressionCompiler.Parse(string)` produces a language AST. `Compile<TContext, TResult>(tree, options)` lowers that AST to an `Expression<Func<TContext, TResult>>`. The language name keys the compiler in DI. AIP supports predicates; CEL also supports computed values with a compatible context and result type.

`IExpressionPushdownPlanner.Plan(tree, capabilities, elementType)` reports the backend predicate and remaining local predicate. `IExpressionReferenceProvider.Analyze(tree)` reports field accesses and output shape before compilation; Insight uses that information to validate public plan fields. See [Custom language](custom-language.md) for extension requirements.

`IOrderCompiler` is unkeyed. `UseOrdering()` or `AddOrderExpressions()` registers it independently of the chosen filter language. Implement both entry points when supplying a custom order compiler:

- `CompileOrder<T>(string)` parses the [resource ordering expression](aip.md) and builds an `OrderBy`/`ThenBy` query transform.
- `CompileOrder<T>(IReadOnlyList<OrderKey> keys, string? contextAlias)` consumes the result of `Parse(string)` directly. Insight passes the repository source alias. For `s.address.city` with alias `s`, bind `address.city` on the row. A single field named `s` still binds as a field.

## Language profiles

A profile holds an ordered list of enabled languages plus module filtering and scan settings. The `UseAip()` and `UseCel()` extensions register keyed services and enable an entry through `IExpressionLanguageBuilder`. A raw `AddAipExpressions()` or `AddCelExpressions()` call registers services and global defaults without enabling a module entry.

A null, empty, or whitespace-only requested language selects the first entry; a nonblank request matches an enabled name ordinally. An empty profile or an unknown name raises `UnknownExpressionLanguageException`. The resolver returns the effective mode and limit for the selected entry, not the compiler itself.

| Setting | Resolution |
| --- | --- |
| `Filtering` | Intersect the descriptor, module profile and language entry. `Strict` at any level wins. `Residual` applies if at least one level selects it and none select `Strict`. All `Default` resolves to `Strict`. |
| `MaxResidualScanRows` | Use the first positive value from the entry, then profile, then descriptor; otherwise use `10_000`. |
| `SupportsValues` | A descriptor capability read by consumers that need value-producing expressions, including computed expressions in Insight. It does not select a language or change its filtering mode. |

In `Strict`, Resource requires repository preparation of the whole predicate. In `Residual`, an optional keyed planner can split off a native candidate; without one, Resource evaluates the whole unprepared predicate within the scan limit. See [Pushdown and residual evaluation](pushdown.md).

## Cache and options

`ExpressionCache` keeps bounded process-wide caches for parsed trees, compiled lambdas, and delegates. The parse key for the built-in languages is the language name plus input text. Both compilers use a structural AST fingerprint for compiled lambdas, together with context type, result type, and compile options; CEL skips the lambda cache for constants it cannot fingerprint. Delegate reuse is by lambda reference, not structural equality. Concurrent misses may do duplicate work before one value wins insertion.

`ExpressionCompileOptions.Fingerprint` includes the built-in version tag, the optional `ContextAlias`, and the names and runtime identities of registered `ExpressionFunction` objects. Build predictable functions when caching; application-owned mutable state captured by a function is not part of the fingerprint. `Snapshot()` copies the bindings and alias, not the delegate state.

## Dynamic values

Alias-keyed row contexts can be represented as nested string-keyed dictionaries. `DynamicValues.Member` distinguishes an absent key (`Missing`) from a key with a null value. For AIP dynamic comparisons, a missing operand fails both equality and inequality; two nulls are equal. Integral and decimal comparisons preserve precision when possible; a comparison involving floating point proceeds in `double`. CEL has its own numeric and collection rules in `CelValues`, even when the row lookup uses `DynamicValues`.

## See also

- [AIP filtering and ordering](aip.md)
- [CEL expressions](cel.md)
- [Pushdown and residual evaluation](pushdown.md)
- [Custom language contract](custom-language.md)
- [Resource filtering](../resource/filtering.md)
