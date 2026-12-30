# Report definitions

A report definition resolves to one `QueryInsightRequest`. Reports locate a definition through
`IReportDefinitionStore`, then pass the resolved query through `IReportDefinitionAdvisor` before
Insight builds the plan.

## Where the code lives

- `src/Schemata.Report.Foundation/Definitions/CompositeReportDefinitionStore.cs` resolves the registered sources in order.
- `src/Schemata.Report.Foundation/Definitions/ConfigurationReportDefinitionStore.cs` and `DatabaseReportDefinitionStore.cs` load definitions.
- `src/Schemata.Report.Foundation/SchemataReportBuilder.Dsl.cs` and `Dsl/ReportDefinitionBuilder.cs` register and construct DSL definitions.

## Definition sources and precedence

The built-in `IReportDefinitionSource` registrations have this precedence:

| Order | Source | Resolves |
| ---: | --- | --- |
| 1 | `ConfigurationReportDefinitionStore` | Entries in `SchemataReportOptions.Definitions`, including expression definitions and DSL definitions. |
| 2 | `DatabaseReportDefinitionStore<TReport>` | Persisted `TReport` rows through `IRepository<TReport>`. |

`CompositeReportDefinitionStore` resolves sources in DI registration order and returns the first
result. A configuration definition wins when both sources resolve the same lookup name.
Periodic enumeration also consults earlier sources, including nonperiodic definitions that
shadow periodic definitions of the same name. For a job targeting a canonical Report subject
(`reports/{report}`), startup reconciliation and periodic generation look up the public leaf name
through the same store and check whether the winner matches the job's slot.

A host can replace `IReportDefinitionStore` through dependency injection. The replacement
determines both named generation and scheduling; return the same current effective definitions
from `ResolveAsync` and `ListPeriodicAsync`. A replacement can return projections without
persistence metadata. A persisted UID identifies the definition; a concurrency token allows
Report to compare its revision with the committed mutation. The application owns the ambiguity
when a projection omits the UID: Report uses the projection as returned and cannot distinguish
a same-name recreation from a fallback. For a Report-owned occurrence, the default store checks
current metadata before resolving the eligible winner's query. A replacement supplies metadata
and query together through its existing `ResolveAsync` method. See
[Definition changes](scheduling.md#definition-changes).

Program-backed definitions are held by `ConfigurationReportDefinitionStore`. `Define` registers an
`IReportDefinitionProvider` under the report name and writes a program registration into
`SchemataReportOptions.Definitions`; the provider is not a third top-level definition store.

## Persisted entities and names

The three Report entities carry these `[CanonicalName]` patterns:

| Entity | Pattern | Role |
| --- | --- | --- |
| `SchemataReport` | `reports/{report}` | Definition row. |
| `SchemataReportSnapshot` | `reports/{report}/snapshots/{snapshot}` | Persisted materialization header. |
| `SchemataReportSnapshotChunk` | `reports/{report}/snapshots/{snapshot}/chunks/{chunk}` | Internal persisted row-data chunk. |

Report and snapshot headers are registered resources. Chunks are internal storage rows and are not
mapped by either Report feature. See [Report transports](transports.md#protocol-requirements) for
the resource name assessment.

`SchemataReport` stores an expression definition in `Definition` or a program provider key in
`Provider`, selected by `SourceKind`. It also holds periodic schedule settings and retention.
Snapshot headers, not definition rows, store result schema, counts, and materialization errors.

## Configuration definitions

Add an expression definition through `SchemataReportOptions.Definitions`. `Query` identifies an
expression-backed registration; `SourceKind` defaults to `ReportSourceKind.Expression`.

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Insight.Skeleton.Queries;

builder.UseSchemata(schema => {
    schema.UseReport(options => options.Definitions.Add(new() {
        Name = "student-roster",
        Query = new QueryInsightRequest {
            Sources = [new() { Alias = "student", Name = "students" }],
            Selections = [new() { Field = "full_name" }],
        },
    }));
});
```

`ConfigurationReportDefinitionStore` materializes a `SchemataReport` from the registration. An
expression registration without `Query` raises `InvalidOperationException` when resolution occurs.

## Program definition DSL

`SchemataReportBuilder<TReport, TSnapshot, TChunk>.Define(string, Action<ReportDefinitionBuilder>)`
adds a program-backed definition. It accepts one unique non-empty name per builder and returns `void`.

```csharp
using Microsoft.AspNetCore.Builder;

builder.UseSchemata(schema => {
    var reports = schema.UseReport();
    reports.Define("student-roster", definition => definition
        .From("students", alias: "student")
        .Where("age >= 18")
        .Select("full_name")
        .Select("age"));
});
```

| `ReportDefinitionBuilder` method | Effect |
| --- | --- |
| `From(string source, string alias)` | Binds a registered Insight source to a request alias. |
| `Where(string expression, string? language = null)` | Adds an Insight filter. |
| `GroupBy(IEnumerable<string> keys, Action<ReportAggregationBuilder> configure)` | Adds grouping and aggregation definitions. |
| `Select(string field)` | Projects a field. |
| `SelectExpression(string expression, string alias, string? language = null)` | Projects a computed expression under an alias. |
| `Periodic(string? cron = null, TimeSpan? interval = null)` | Marks the definition periodic with exactly one schedule form. |
| `Retain(int? days = null, int? count = null)` | Sets the successful-snapshot age and/or count limits. |

`ProgramReportDefinitionProvider.GetDefinitionAsync` builds a fresh `QueryInsightRequest` from the
DSL definition. The DSL registers the provider using the report name as its key.
Configuration-supplied program registrations can name a different provider key.

## Database definitions

`DatabaseReportDefinitionStore<TReport>` reads the matching `TReport` row from
`IRepository<TReport>`. An expression-backed row deserializes `Definition` as `QueryInsightRequest`;
a program-backed row resolves its `Provider` as keyed `IReportDefinitionProvider`. A missing
repository fails when this source resolves a definition, rather than during Report startup.

Inline and stored queries use the same [transformation pipeline](../insight/planning.md#transformation-pipeline).

## See also

- [Overview](overview.md) — startup, options, and repository boundaries
- [Generation](generation.md) — named and inline execution
- [Scheduling](scheduling.md) — periodic metadata and initialization
