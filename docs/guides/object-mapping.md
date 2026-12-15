# Object mapping

Give the Student API separate input, detail and list-item DTOs while keeping `Student` as the
database type. Start with the working HTTP application in [Getting Started](getting-started.md).

## Add the mapping package

`Schemata.Application.Complex.Targets` includes `Schemata.Mapping.Mapster`. If you composed the
application without that target package, add the Mapster adapter:

```shell
dotnet add package --prerelease Schemata.Mapping.Mapster
```

## Create the DTOs

`StudentRequest.cs` is the input for `POST` (create) and `PATCH` (update). `IUpdateMask` carries a
field mask for partial updates; `IValidation` enables dry-run requests:

```csharp
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

public record StudentRequest : ICanonicalName, IFreshness, IUpdateMask, IValidation
{
    public string? FullName { get; set; }
    public int?    Age      { get; set; }

    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag     { get; set; }
    public string? UpdateMask    { get; set; }
    public bool    ValidateOnly  { get; set; }
}
```

`StudentDetail.cs` is the output for single-entity responses. Keep the soft-delete fields
if clients should see tombstone metadata:

```csharp
using System;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

public record StudentDetail : ICanonicalName, IFreshness, ITimestamp, ISoftDelete
{
    public string? FullName { get; set; }
    public int     Age      { get; set; }

    public string?   Name          { get; set; }
    public string?   CanonicalName { get; set; }
    public string?   EntityTag     { get; set; }
    public DateTime? CreateTime    { get; set; }
    public DateTime? UpdateTime    { get; set; }
    public DateTime? DeleteTime    { get; set; }
    public DateTime? PurgeTime     { get; set; }
}
```

`StudentSummary.cs` is the output for list responses:

```csharp
using Schemata.Abstractions.Entities;

public record StudentSummary : ICanonicalName
{
    public string? FullName      { get; set; }
    public int     Age           { get; set; }
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
}
```

## Configure mappings

In `Program.cs`, replace the existing `schema.UseMapster()` call with the following chain.
A field rule registers each pair for the selected engine. Other matching members can follow
the engine's conventions.

```csharp
schema.UseMapster()
      .Map<Student, StudentDetail>(map => map.For(d => d.FullName).From(s => s.FullName))
      .Map<Student, StudentSummary>(map => map.For(d => d.FullName).From(s => s.FullName))
      .Map<StudentRequest, Student>(map => map.For(d => d.FullName).From(s => s.FullName));
```

## Update the resource registration

Point `Use<>()` at the new types:

```csharp
schema.UseResource()
      .MapHttp()
      .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
```

| Parameter  | Type             | Purpose                                  |
| ---------- | ---------------- | ---------------------------------------- |
| `TEntity`  | `Student`        | Persistent entity stored in the database |
| `TRequest` | `StudentRequest` | Input DTO for `POST` and `PATCH`         |
| `TDetail`  | `StudentDetail`  | Output DTO for single-entity responses   |
| `TSummary` | `StudentSummary` | Output DTO for list responses            |

## Select the fields to update

Pass comma-separated `snake_case` paths in `update_mask` to select the business fields a PATCH
overwrites. A selected nullable field can be cleared. Omit the mask for a merge: a matching
source member that is null or blank keeps its destination value. `StudentRequest.Age` is nullable
so an omitted age stays distinguishable from an explicitly supplied zero. Use `*` to select all
writable fields; the handler still preserves its system-managed fields.

## Verify

```shell
dotnet run
```

```shell
curl -X POST http://localhost:5000/v1/students \
     -H "Content-Type: application/json" \
     -d '{"full_name":"Alice","age":20}'
```

The create response should contain the detail fields, including the canonical `name` and
timestamps. Set `student_url` to the new instance's URL, then patch only `age`:

```shell
curl -X PATCH "$student_url" -H 'Content-Type: application/json' -d '{"age":21,"update_mask":"age"}'
curl "$student_url"
curl http://localhost:5000/v1/students
```

The instance should keep `full_name` as `Alice` and return age `21`. The list returns summary items,
which omit timestamps and ETags.

## Next steps

- [Concurrency and Freshness](concurrency-and-freshness.md) — `StudentRequest`/`StudentDetail` already implement `IFreshness`
- [Validation](validation.md) — `StudentRequest` already implements `IValidation`
- [Filtering and Pagination](filtering-and-pagination.md) — list endpoint returns `StudentSummary`

## See also

- [Mapping overview](../documents/mapping/overview.md) — `ISimpleMapper`, merge and mask semantics
- [Multi-engine mapping](../cookbook/multi-engine-mapping.md) — switching engines and field masks
