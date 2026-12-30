# Insight

Query Student rows through a named public projection, then add a computed column. Start with
[Getting Started](getting-started.md) and its Student repository. Put a few Students into the
development database, with at least one aged 18 or older.

## Add the packages

```shell
dotnet add package --prerelease Schemata.Insight.Foundation
dotnet add package --prerelease Schemata.Insight.Http
dotnet add package --prerelease Schemata.Expressions.Aip
dotnet add package --prerelease Schemata.Expressions.Cel
dotnet add package --prerelease Schemata.Expressions.Order
```

## Enable Insight

Add these imports to `Program.cs` and put the registration inside the existing `UseSchemata`
callback. Reuse the existing `AppDbContext` factory and Student repository.

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Order;
using Schemata.Insight.Foundation.Drivers;

var insight = schema.UseInsight(i => {
    i.UseAip().UseCel().UseOrdering();
    i.AddRepositorySource<Student, StudentRow>("students",
        student => new StudentRow { FullName = student.FullName, Age = student.Age });
    i.AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
});
insight.MapHttp();
```

Add the public row type in `StudentRow.cs`. The registered projection supplies the two queryable
fields; it does not expose the rest of the Student entity.

```csharp
public sealed class StudentRow
{
    public string? FullName { get; set; }
    public int Age { get; set; }
}
```

## Filter and order rows

Start the app with `dotnet run`. Send this request to the address printed by your host:

```http
POST /v1/insight:query
Content-Type: application/json

{
  "sources": [{ "alias": "s", "name": "students" }],
  "transformations": [
    { "filter": { "source": "age >= 18" } },
    { "order_by": "age desc, full_name" }
  ],
  "selections": [
    { "field": "s.full_name", "alias": "full_name" },
    { "field": "s.age", "alias": "age" }
  ],
  "page_size": 10
}
```

`students` selects the registered source and `s` is its alias within this request. Put one operation
in each array item. The filter uses the first enabled expression language. The sort puts older
students first and uses ascending `full_name` to break ties.

## Add a computed column

Send a new request to the same endpoint. Set the expression slot's language to CEL, which can
return a value rather than a predicate:

```json
{
  "sources": [{ "alias": "s", "name": "students" }],
  "transformations": [
    {
      "compute": [
        {
          "alias": "age_next_year",
          "expression": { "source": "double(s.age) + 1.0", "language": "cel" }
        }
      ]
    }
  ],
  "selections": [
    { "field": "s.full_name", "alias": "full_name" },
    { "field": "age_next_year", "alias": "age_next_year" }
  ]
}
```

## Verify

For the first query, check that `rows` contains only students aged at least 18, in descending age
order, and that `schema` describes `full_name` and `age`. `total_size` counts the matching rows with
the default total-size mode. If the response contains `next_page_token`, resend the same request
with that value in its `page_token` field.

For the computed query, check that each `age_next_year` payload represents the student's age plus
one. The value is dynamic: JSON carries its kind and value together, as in
`{"kind":"double","value":"37"}` for a student aged 36.

## Next steps

- [Federated query](../cookbook/federated-query.md): join two sources and project a nested collection.
- [Reports](report.md): persist an Insight result and page its snapshot rows.

## See also

- [Insight planning](../documents/insight/planning.md)
- [Insight drivers](../documents/insight/drivers.md)
- [Insight transports](../documents/insight/transports.md)
