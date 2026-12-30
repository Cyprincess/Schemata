# Custom expression language

## What you'll build

Add a `simple` resource filter that accepts `age = 20` on the Student API. The compiler emits a LINQ predicate for the repository query. The language is predicate-only and uses strict filtering.

## Prerequisites

- The HTTP Student API and database from [Getting started](../guides/getting-started.md).
- A reference to `Schemata.Expressions.Skeleton` in the project that implements the language.
- Two students with different ages, one aged 20.

## Step 1: Parse and compile the filter

Add `SimpleCompiler.cs` next to `Student.cs`. Parse first, keeping the integer in an immutable tree. This grammar accepts one equality with a nonnegative 32-bit integer.

```csharp
using System;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Schemata.Expressions.Skeleton;

public sealed record SimpleTree(int Age) : IExpressionTree
{
    public string Language => SimpleCompiler.Name;
}

public sealed class SimpleCompiler : IExpressionCompiler
{
    public const string Name = "simple";
    public string Language => Name;

    public IExpressionTree Parse(string source)
    {
        var match = Regex.Match(source, @"\Aage\s*=\s*([0-9]+)\z", RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var age)) {
            throw new ExpressionException("Expected age = <nonnegative 32-bit integer>.");
        }

        return new SimpleTree(age);
    }

    public Expression<Func<TContext, TResult>> Compile<TContext, TResult>(
        IExpressionTree tree, ExpressionCompileOptions? options = null)
    {
        if (tree is not SimpleTree filter || typeof(TContext) != typeof(Student) || typeof(TResult) != typeof(bool)) {
            throw new ExpressionException("The simple language compiles Student predicates only.");
        }

        var student = Expression.Parameter(typeof(Student), "student");
        var member = Expression.Property(student, nameof(Student.Age));
        var body = Expression.Equal(member, Expression.Constant(filter.Age));
        return Expression.Lambda<Func<TContext, TResult>>(body, student);
    }
}
```

## Step 2: Register and enable the language

Add `SimpleExpressionExtensions.cs`. Key the compiler and descriptor by the same name, then enable that name in the module profile.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Expressions.Skeleton;

public static class SimpleExpressionExtensions
{
    public static T UseSimple<T>(this T builder) where T : IExpressionLanguageBuilder
    {
        builder.Services.TryAddKeyedSingleton<IExpressionCompiler, SimpleCompiler>(SimpleCompiler.Name);
        builder.Services.TryAddKeyedSingleton<ExpressionLanguageDescriptor>(
            SimpleCompiler.Name,
            new ExpressionLanguageDescriptor(SimpleCompiler.Name, FilteringMode.Strict, 0));
        builder.Languages.Enable(SimpleCompiler.Name);
        return builder;
    }
}
```

In the guide's existing `UseSchemata` configuration, change the resource builder chain to enable the language before registering `Student`. The web project supplies the `Microsoft.AspNetCore.Builder` import through its implicit usings. Keep the rest of the host configuration unchanged.

```csharp
schema.UseResource()
      .UseSimple()
      .MapHttp()
      .Use<Student>();
```

The resource handler resolves the keyed compiler when a non-empty `filter` selects `simple`. Strict mode requires the repository to prepare the whole predicate. The Student SQLite mapping supports this integer comparison.

## Step 3: Verify the results

Restart the app, adjust the port to match its URL, and request the Student collection:

```shell
curl -G 'http://localhost:5000/v1/students' \
     --data-urlencode 'language=simple' \
     --data-urlencode 'filter=age = 20'
```

Check that the response includes the student aged 20 and excludes the other student. Replace `=` with `>` and check that the response reports the `INVALID_FILTER` field violation. When `simple` is the first enabled language, omitting `language` selects it for a non-empty filter.

## Common pitfalls

- An unkeyed compiler, or a keyed compiler without an enabled profile entry, is not selected by this resource endpoint.
- This example compiles only `Student` predicates. Enabling `simple` on the Resource module makes it selectable for all resources in that module, so keep this example in the Student host or implement the other context types your host accepts.
- Strict mode leaves translation to the repository provider. Keep the emitted expression within the provider's supported operators.
- Insight also needs a keyed `IExpressionReferenceProvider` and a compiler that understands the contexts used by the plan. A resource-only language does not meet those requirements automatically.

## See also

- [Custom language contract](../documents/expressions/custom-language.md)
- [Expressions overview](../documents/expressions/overview.md)
- [Pushdown and residual evaluation](../documents/expressions/pushdown.md)
