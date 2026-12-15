# CEL expressions

`Schemata.Expressions.Cel` compiles a subset of the [Common Expression Language (CEL)](https://github.com/cel-expr/cel-spec/blob/cb51b4176013ad19bd00df94be273c322916a620/doc/langdef.md) to LINQ expression trees. It provides a typed CLR path for queries and a value evaluator for dynamic contexts.

## Where the code lives

| Concern | Source |
| --- | --- |
| Grammar and expression compilation | `src/Schemata.Expressions.Cel/CelParser.cs`, `CelCompiler.cs`, `CelCompileVisitor.cs` |
| Scalar, collection and time semantics | `src/Schemata.Expressions.Cel/CelValues.cs` (including the key comparer), `CelTimestamp.cs`, `CelDuration.cs`, `CelError.cs` |
| Integration | `src/Schemata.Expressions.Cel/ServiceCollectionExtensions.cs`, `ExpressionLanguageBuilderExtensions.cs`, `CelReferenceProvider.cs`, `CelPushdownPlanner.cs` |
| Cache identity | `src/Schemata.Expressions.Cel/CelTreeFingerprint.cs` |
| Conformance scope | `tests/Schemata.Expressions.Cel.Tests/Conformance/CelSpecLoader.cs`, `cel-spec-skips.txt`; `specs/cel` |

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
| CLR entity or other statically typed object | Resolve CLR members and emit LINQ operators. Integral `+`, `-` and `*` use checked arithmetic. Invalid typed combinations fail compilation or evaluation depending on the operator. |
| `object`, a compatible `IReadOnlyDictionary<string, object?>` / `IDictionary<string, object?>`, or `IDictionary` | Evaluate through `CelValues`. Request `object?` for CEL values, including `CelError`. Request `bool` for a predicate: only CEL `true` passes. Errors, null, and other values do not match. |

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

The result is `20L`. Missing members stay distinguishable from explicit null; `has(o.amount)` tests presence without requiring a value result from that member.

## Value semantics

- Strings use Unicode code points for length and ordering. Lists and maps compare structurally, including nested values; map entry order does not matter.
- Value-mode integral pairs retain signed and unsigned precision. Mixed integer and double operands compare in the double domain after range checks. A large integer can therefore compare equal to a rounded double.
- Map keys use lossless matching across numeric types. Keys `1` and `1.0` identify the same entry; `9007199254740993` and `9007199254740992.0` do not. The signed-integer lower endpoint `-9223372036854775808` and its double representation also remain distinct keys.
- `int(double)` rejects the rounded `Int64` endpoints. `uint(double)` accepts zero and rejects negatives and values at or above `18446744073709551616.0`. A successful conversion truncates toward zero.
- Value-mode `matches` uses .NET regex with a 100 ms timeout. Invalid patterns and timeouts produce `CelError`; typed local evaluation uses the regex call directly. Do not assume .NET pattern semantics match another CEL host.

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
