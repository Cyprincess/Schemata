# AIP filtering and ordering

`Schemata.Expressions.Aip` implements a predicate language based on [AIP-160](https://google.aip.dev/160). The separate `Schemata.Expressions.Order` package handles the [AIP-132 ordering syntax](https://google.aip.dev/132#ordering) regardless of the filter language. This page describes the behavior of activated resource List endpoints, not whole-method conformance.

## Where the code lives

| Concern | Source |
| --- | --- |
| Grammar, compilation and reference analysis | `src/Schemata.Expressions.Aip/AipParser.cs`, `AipCompiler.cs`, `AipCompileVisitor.cs`, `AipReferenceProvider.cs` |
| Functions and pushdown | `src/Schemata.Expressions.Aip/AipBuiltInFunctions.cs`, `AipPushdownPlanner.cs` |
| Ordering | `src/Schemata.Expressions.Order/OrderCompiler.cs` |
| Shared List handler | `src/Schemata.Resource.Foundation/ResourceOperationHandler.List.cs` |
| Transport | `src/Schemata.Resource.Http/ResourceController.cs`, `ListRequestBindingMetadataProvider.cs`; `src/Schemata.Resource.Grpc/ResourceService.cs`, `ResourceServiceMethodProvider.cs` |
| Error mapping | `src/Schemata.Abstractions/Exceptions/ValidationException.cs`, `src/Schemata.Transport.Http/Extensions/ApplicationBuilderExtensions.cs`, `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs` |

## Activation

Call `UseAip()` on the resource builder to enable `aip` in its module profile. `AddAipExpressions()` registers a keyed compiler, planner, reference provider, and descriptor without enabling a profile. The descriptor marks AIP as predicate-only. Enable ordering separately with `UseOrdering()` or register `AddOrderExpressions()` to supply the unkeyed `IOrderCompiler`. [Language profiles](overview.md#language-profiles) explains default choice and filtering modes.

## Syntax and evaluation

See the [filter and ordering grammar](../../ebnf-filtering.txt) for parser rules. Case-insensitive `OR` binds more tightly than explicit `AND` or juxtaposition. `NOT` and `-` both negate a term. Use parentheses to make grouping clear:

```text
age >= 21 AND (full_name = 'Alice' OR full_name = 'Bob')
```

Quote strings with punctuation or spaces. On typed contexts a bare name tests the referenced field: for booleans it tests the value; for collections it tests that an element exists; for references or nullable values it tests presence. An unresolved bare word does not search across the resource. Member resolution accepts CLR names and common wire-name forms. A typed comparison whose intermediate access encounters null evaluates that restriction as a nonmatch before surrounding boolean operators apply.

`=` on a string supports quoted edge wildcards: `'Ada*'` matches a prefix, `'*Ada'` a suffix, and `'*Ada*'` a substring. A quoted bare `'*'` matches any non-null string, including an empty one. An interior wildcard is not a glob. Typed string ordering comparisons use ordinal comparison. Native execution requires the [repository to establish equivalent selection](../repository/providers.md).

`:` supports string substring matching, collection membership, repeated-field traversal such as `authors.name:'Ada'`, and key membership for supported dictionaries. Use a quoted `'*'` for presence: a collection must be nonempty, and other reference or nullable values must be non-null. A nonnullable scalar always passes that presence test. The compiler does not treat protobuf default values as absent.

Quoted timestamp values can bind to `DateTime` or `DateTimeOffset`. `DateTimeOffset.TryParse` handles the conversion without enforcing strict [RFC 3339 §5.6](https://www.rfc-editor.org/rfc/rfc3339#section-5.6) syntax. A `TimeSpan` comparison accepts seconds literals such as `20s` and `1.2s`. Numeric tokenization tries integer first unless a decimal point and digit follow; do not rely on integer-shaped exponent notation such as `1e3` being read as a single value.

## Resource requirement matrix

The following applies when the List endpoint is mapped, `aip` handles the filter, and the order compiler is registered for the ordering rows. HTTP binds query parameters; gRPC reads the corresponding List request fields. Both send a List query through the same dispatcher and handler.

| Requirement | HTTP | gRPC | Implementation boundary |
| --- | --- | --- | --- |
| AIP-160: one string `filter` when filtering is offered (SHOULD) | Enforced | Enforced | `filter` is the expression; `language` selects the evaluator rather than providing another filter. |
| AIP-160: bare literals normally match across fields; services may document a subset (SHOULD / MAY) | Not implemented | Not implemented | Bare field tests replace cross-field literal search; the compiler provides no ranking or scoring. |
| AIP-160: `AND`, `OR`, and both negation forms (SHOULD; both negations required if supported) | Enforced | Enforced | The grammar preserves OR-before-AND precedence and also accepts lowercase operators. |
| AIP-160: six comparison operators and typed literal conversions (SHOULD) | Partial | Partial | Operators are available, but operand support follows CLR types. Conversion does not validate every standardized form or enum value. |
| AIP-160: field on the left, only literals and logical operators on the right (MUST) | Not implemented | Not implemented | Typed member binding can resolve either operand to a field; the compiler does not enforce these operand roles. |
| AIP-160: dot traversal (SHOULD) | Enforced | Enforced | Typed compilation resolves member paths and guards comparisons through null intermediates. |
| AIP-160: do not traverse a repeated field outside `:` (MUST NOT) | Not implemented | Not implemented | A numeric dot segment can select an element on some collection paths. |
| AIP-160: `:` for collection, map and message tests (MUST) | Partial | Partial | Membership and presence depend on the mapped CLR type; non-default message-field presence is not enforced. |
| AIP-160: invalid syntax or schema should return `INVALID_ARGUMENT` (SHOULD) | Partial: HTTP 422 with canonical `INVALID_ARGUMENT` for filter validation errors | Partial: gRPC `INVALID_ARGUMENT` for filter validation errors | Parsing requires end-of-input after optional whitespace. Some unresolved comparison operands can bind as string constants. Strict List also rejects predicates the repository cannot prepare. |
| AIP-132: string `order_by`, comma-separated fields, ascending by default, `desc`, insignificant surrounding spaces and dot paths (SHOULD) | Enforced | Enforced | `OrderCompiler` also accepts `asc` and skips empty comma segments. `ResourceOperationHandler.ListAsync` adds the resource key as an ordering fallback or tie-breaker. |
| AIP-132: natural ordering or documented deviation (SHOULD / MUST) | Application responsibility | Application responsibility | The built-in compiler orders the typed member through the repository provider. Document any collation, null ordering or custom comparator deviations. |

Detected filter and order failures become field violations with reasons `INVALID_FILTER` and `INVALID_ORDER_BY`. HTTP uses the validation exception's 422 status rather than the 400 mapping in [`google.rpc.Code`](https://github.com/googleapis/googleapis/blob/master/google/rpc/code.proto); gRPC maps its canonical code to `INVALID_ARGUMENT`.

## Extension points

For direct compilation on typed contexts, `ExpressionCompileOptions.Functions` binds named functions ahead of built-ins. The built-in `timestamp(s)` returns a `DateTime`; `duration(s)` sums integer `h`, `m`, and `s` components into a `TimeSpan`. These functions need one argument that lowers to a string constant; the grammar itself allows nested calls. The default Resource handler does not pass custom compile options. Consumers exposing extra functions must document them as required by AIP-160.

## Caveats

- `Parse` returns a cached tree with immutable parser-produced collections. `Compile` keys the lambda by the tree's structure, target types and function bindings rather than the source annotation.
- Dynamic dictionary contexts use different member resolution and comparison logic from typed resources. AIP rejects function calls in dynamic mode.
- The parser consumes the entire input, but parsing alone does not establish whether the repository can execute the compiled predicate with equivalent results. See [Pushdown and residual evaluation](pushdown.md) for the separate preparation and local evaluation steps.

## See also

- [Expressions overview](overview.md)
- [Resource filtering](../resource/filtering.md)
- [CEL expressions](cel.md)
- [Pushdown and residual evaluation](pushdown.md)
