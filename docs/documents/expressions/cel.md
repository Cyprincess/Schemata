# CEL expressions

`Schemata.Expressions.Cel` compiles a subset of the [Common Expression Language (CEL)](https://github.com/cel-expr/cel-spec/blob/cb51b4176013ad19bd00df94be273c322916a620/doc/langdef.md) to LINQ expression trees. It provides a typed CLR path for queries and a value evaluator for dynamic contexts.

## Where the code lives

| Concern | Source |
| --- | --- |
| Grammar and expression compilation | `src/Schemata.Expressions.Cel/CelParser.cs`, `CelCompiler.cs`, `CelCompileVisitor.cs` |
| Scalar, collection and time semantics | `src/Schemata.Expressions.Cel/CelValues.cs` (including the key comparer), `CelTimestamp.cs`, `CelDuration.cs`, `CelError.cs` |
| Integration | `src/Schemata.Expressions.Cel/ServiceCollectionExtensions.cs`, `ExpressionLanguageBuilderExtensions.cs`, `CelReferenceProvider.cs`, `CelPushdownPlanner.cs` |
| Cache identity | `src/Schemata.Expressions.Cel/CelTreeFingerprint.cs` |
| Conformance scope | `tests/Schemata.Expressions.Cel.Integration.Tests/Conformance/CelSpecLoader.cs`, `cel-spec-skips.txt`; `specs/cel` |

## Registration

`AddCelExpressions()` registers the compiler, reference provider, pushdown planner, and descriptor under `cel`. The descriptor marks the compiler as value-capable. `UseCel()` also enables the language in a module profile. Selecting CEL for filters does not select an order compiler; register that independently.

## Supported syntax

| Form | Examples |
| --- | --- |
| Numbers and other literals | `42`, `0x1F`, `42u`, `3.14`, `1e10`, `true`, `false`, `null` |
| Strings and bytes | `'text'`, `"text"`, `r"raw"`, `r"""raw multiline"""`, `b"bytes"` |
| Comparison and boolean operators | `==`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `&&`, `\|\|`, `!` |
| Arithmetic and conditional | `+`, `-`, `*`, `/`, `%`, `condition ? a : b` |
| Access and values | `o.amount`, `items[0]`, `[1, 2]`, `{"name": "Ada"}` |
| Calls and macros | `has(o.amount)`, `size(items)`, `text.startsWith('A')`, `items.exists(x, x > 0)` |

The syntax accepted by the parser is broader than the set that can run in typed mode or translate to a backend. Indexing and conversions such as `timestamp`, `duration`, `uint` and `dyn` use the value evaluator. Ordinary quoted strings decode `\xNN` and `\XNN` with exactly two hexadecimal digits.

## Typed and value modes

| Context passed to `Compile` | Evaluation |
| --- | --- |
| CLR entity or other statically typed object | Resolve CLR members and macro variables to their declared types and emit typed LINQ operators. Integral `+`, `-` and `*` use checked arithmetic. CLR numeric promotion applies before the operation, including promotion of `int` and `uint` to `long`. |
| `object`, a compatible `IReadOnlyDictionary<string, object?>` / `IDictionary<string, object?>`, or `IDictionary` | Evaluate through `CelValues`. A dictionary key can be present with a null value. |

For a typed CLR property, `has(full_name)` tests whether `FullName` has a value, even inside a larger predicate. For dictionary selection, `has(student.full_name)` tests whether the key exists, even when its value is null.

A dominating `true` for `||` or `false` for `&&` masks evaluation errors from the other operand. A dominating left operand skips the right operand. A null operand used as a boolean produces an error, so it cannot determine the result of `&&` or `||`. `exists` and `all` apply the same masking rules across elements. A null macro source is an error, not an empty collection.

Request `object?` to observe undominated `CelError` values, including checked overflow, division by zero, invalid regular expressions, null map keys, and member selection on a null element. For a `bool` predicate, such an error is a non-match. Other typed result types can throw on evaluation.

Homogeneous list literals retain their inferred CLR element type, including nested lists. Macros retain that type for compatible conditional branches and for a typed list paired with an empty literal. A conditional whose lists have no shared CLR element type yields a list of boxed elements. Iterating over `[amount]` retains the checked width of an `int` field, and iterating over a list of `decimal` values retains CLR decimal arithmetic.

Request `List<T>` for a compatible typed result or specify boxed elements, including in nested shapes such as `List<List<object?>>`. A null result stays null. An `object` result can carry an inferred CLR list directly; value mode accepts that list in a dictionary input and retains byte strings as bytes.

List membership uses structural CEL equality. Nested collections compare by content, and `NaN` does not match itself, even in a shared CLR collection. Integral CLR values match `decimal` elements when their values are exactly equal. Map equality matches distinct keys in both directions, using lossless numeric key comparisons across CLR integer widths. Equivalent keys in the same typed map literal produce an evaluation error.

In value mode, nested string-keyed dictionaries can represent aliases. The following evaluates a scalar against a dictionary row:

```csharp
using System.Collections.Generic;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Skeleton;

var compiler = new CelCompiler();
var tree = compiler.Parse("o.amount * 2");
var expression = compiler.Compile<IReadOnlyDictionary<string, object?>, object?>(tree);
var row = new Dictionary<string, object?> {
    ["o"] = new Dictionary<string, object?> { ["amount"] = 10L },
};
var result = ExpressionCache.GetOrAddDelegate(expression)(row);
```

The result is `20L`. A missing dictionary member stays distinct from an explicitly present null.

## Value semantics

- Strings use Unicode code points for length and ordering. Lists and maps compare structurally, including nested values; map entry order does not matter.
- Value-mode integral pairs retain signed and unsigned precision. Mixed integer and double operands compare in the double domain after range checks. A large integer can therefore compare equal to a rounded double.
- Map keys use lossless matching across numeric types. Keys `1` and `1.0` identify the same entry; `9007199254740993` and `9007199254740992.0` do not. The signed-integer lower endpoint `-9223372036854775808` and its double representation also remain distinct keys.
- `int(double)` rejects the rounded `Int64` endpoints. `uint(double)` accepts zero and rejects negatives and values at or above `18446744073709551616.0`. A successful conversion truncates toward zero.
- `matches` uses .NET regex with a 100 ms timeout. Invalid patterns and timeouts enter the CEL error path for `object?` and `bool` results. Other typed result types can surface .NET regex exceptions. Pattern behavior can differ from other CEL hosts.

## Extension points

`ExpressionCompileOptions` can bind functions and a context alias. `CelReferenceProvider` reports field references even when lowering would erase the access. `CelPushdownPlanner` classifies backend-safe predicates using the element type and capability flags; see [Pushdown and residual evaluation](pushdown.md).

## Caveats

- Treat parser-produced CEL trees as read-only. `Parse` returns a cached instance, while the public `Source` annotation is mutable. The compile cache keys by structural fingerprint and options, not `Source`.
- The parser can accept a valid prefix and leave malformed trailing input unread. It handles raw triple-quoted strings but supports only a subset of the quoted forms in the CEL specification.
- The conformance harness reads selected simple-case suites from the pinned `specs/cel` submodule and evaluates them via dictionary value mode. `cel-spec-skips.txt` lists excluded protobuf cases. Those tests do not establish full syntax, protobuf integration, typed CLR mode, or repository translation conformance.

## See also

- [Expressions overview](overview.md)
- [AIP filtering and ordering](aip.md)
- [Pushdown and residual evaluation](pushdown.md)
- [Custom language contract](custom-language.md)
