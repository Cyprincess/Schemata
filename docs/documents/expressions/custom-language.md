# Custom language contract

An expression language supplies a parser and compiler under a stable DI key. Modules opt in through their own language profiles. Add a reference provider or pushdown planner when the intended consumer needs one.

## Where the code lives

| Concern | Source |
| --- | --- |
| Parse and compile | `src/Schemata.Expressions.Skeleton/IExpressionCompiler.cs`, `src/Schemata.Expressions.Skeleton/IExpressionTree.cs`, `src/Schemata.Expressions.Skeleton/ExpressionCompileOptions.cs` |
| Builder, resolver and defaults | `src/Schemata.Expressions.Skeleton/IExpressionLanguageBuilder.cs`, `src/Schemata.Expressions.Skeleton/ExpressionLanguageResolver.cs`, `src/Schemata.Expressions.Skeleton/ExpressionLanguageDescriptor.cs` |
| Resource filter selection | `src/Schemata.Resource.Foundation/ResourceOperationHandler.List.cs` |
| Insight validation and execution | `src/Schemata.Insight.Foundation/Planning/PublicPlanValidator.cs`, `src/Schemata.Insight.Foundation/Planning/InsightPlanBuilder.cs`, `src/Schemata.Insight.Foundation/Execution/LocalPipelineExecutor.cs` |
| Built-in registration pattern | `src/Schemata.Expressions.Cel/ServiceCollectionExtensions.cs`, `src/Schemata.Expressions.Cel/ExpressionLanguageBuilderExtensions.cs` |

## Parse and compile

Have `Parse` return an `IExpressionTree` with the language name and the information needed to compile or analyze the full input. Treat caller input that cannot be interpreted by the language as failure rather than silently accepting an incomplete expression. Compile the tree to `Expression<Func<TContext, TResult>>` for the context and result types the consumer passes. Use `ExpressionException` for invalid syntax and unsupported operand types; Resource translates it and `ArgumentException` to an `INVALID_FILTER` field violation while parsing, planning, or compiling.

For Resource `Strict` mode, emit an expression the selected repository provider can translate. For local evaluation, consumers can turn a lambda into a delegate with `ExpressionCache.GetOrAddDelegate`. The same expression can compile differently depending on context type, result type, custom function bindings or `ContextAlias`.

## Register services and enable the language

| Service or profile | Required by |
| --- | --- |
| Keyed `IExpressionCompiler` | Consumers that parse and compile this language. |
| Keyed `ExpressionLanguageDescriptor` | Global filtering defaults and value capability. Set `SupportsValues` to `true` only when the compiler supports value-producing contexts. |
| `IExpressionLanguageBuilder.Languages.Enable(name)` | Module requests selecting this language, explicitly or by profile order. A DI registration alone does not enable it. |
| Keyed `IExpressionPushdownPlanner` | Optional candidate splitting for residual filters. Without a planner, residual evaluation applies the whole unprepared predicate within the scan limit. |
| Keyed `IExpressionReferenceProvider` | Insight public expressions, including filter, join, compute, and selection expressions. The validator rejects a language with no provider. |

Use matching names for the compiler, descriptor, extension services, and profile entry. Use a thread-safe implementation for a singleton. An `Add…Expressions` extension can register defaults at host level; a `Use…` extension can enable a language in a module, following the [language profile rules](overview.md#language-profiles). Order-by uses the separate unkeyed `IOrderCompiler` contract and does not follow filter-language selection.

## Extension points

### Reference analysis

`IExpressionReferenceProvider.Analyze(IExpressionTree)` returns `ExpressionReferences` with accesses and the result's `ExpressionShape`. Report accesses before lowering, including accesses in a branch or presence test that compilation might remove. `ExpressionReference.Path` begins at the source, retains typed constant indexes, and can use `ExpressionPathMarker` to represent element or key iteration. Its flags let the validator distinguish ambiguous tokens, repeated traversal, dynamic indexes and type literals. Return the structural result shape so validation can track field access through a computed alias. A predicate with direct field reads can report `ExpressionShape.Scalar`.

### Pushdown

Implement `IExpressionPushdownPlanner` only when you can classify backend-safe constructs for the concrete element type. If semantics depend on null handling, backend collation, numeric behavior, or provider translation that you cannot establish, leave that part in the residual. See [Pushdown and residual evaluation](pushdown.md) for the split contract and scan behavior.

### Caching

Use distinct keys for parsed and compiled artifacts. A parse key can use the original text and language. A compiled key must distinguish structurally different trees, target types, and settings that affect the resulting expression. If you return a shared parsed tree, keep its structure immutable or document it as read-only. Cache only expressions whose compile-time bindings can be reflected in the key.

## See also

- [Custom expression language recipe](../../cookbook/custom-expression-language.md)
- [Expressions overview](overview.md)
- [Pushdown and residual evaluation](pushdown.md)
- [Resource filtering](../resource/filtering.md)
