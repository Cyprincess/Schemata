# Multi-engine mapping

## What you'll build

Switch the Student API from Mapster to AutoMapper while retaining the same DTOs and field-selection rules. Use `ISimpleMapper` in application code and keep engine selection in startup.

## Prerequisites

- Complete [Object mapping](../guides/object-mapping.md) to get `StudentRequest`, `StudentDetail` and `StudentSummary`.
- Add `Schemata.Mapping.AutoMapper` alongside the Mapster adapter supplied by the starting project.

## Step 1: Identify the mapping pairs

The Student app has three pairs: `Student` to `StudentDetail`, `Student` to `StudentSummary`, and `StudentRequest` to `Student`. Keep a field rule in each pair. Calling `.Map<Source, Destination>()` without any rules adds no entries to `SchemataMappingOptions` and does not create an AutoMapper type map.

## Step 2: Select AutoMapper

In `Program.cs`, replace the Mapster mapping chain with the following code. Keep the resource registration unchanged:

```csharp
using Microsoft.AspNetCore.Builder;

schema.UseAutoMapper()
      .Map<Student, StudentDetail>(map => map.For(d => d.FullName).From(s => s.FullName))
      .Map<Student, StudentSummary>(map => map.For(d => d.FullName).From(s => s.FullName))
      .Map<StudentRequest, Student>(map => map.For(d => d.FullName).From(s => s.FullName));
```

Each adapter translates the same configured source and destination expressions into its own engine rules. Switching the startup method does not change the repository or resource handler. Engine-specific converters and construction rules can still produce different values.

## Step 3: Verify a field-selective update

Run the app and create a student with `full_name` and `age`. With `student_url` set to the instance URL, patch the name while sending a different age outside the mask:

```shell
curl -X PATCH "$student_url" -H 'Content-Type: application/json' \
     -d '{"full_name":"Updated","age":99,"update_mask":"full_name"}'
curl "$student_url"
```

The name should change and the age should keep its previous value. Switch back to `UseMapster()` and repeat with another name. The explicit-mask helper projects the request to a temporary destination and copies only the selected fields with either engine.

## Common pitfalls

- Select one engine. The mapping feature uses `TryAddScoped<ISimpleMapper, T>()` and preserves an existing registration.
- A masked nullable field can clear the destination. Keep absent fields out of the mask when the current values should survive.
- `ISimpleMapper.Map(source, destination)` keeps the destination reference. The Mapster adapter reconciles a replacement result into that reference; [Mapster replacement results](../documents/mapping/mapster.md#simplemapper) covers the writable-property limit.

## See also

- [Mapping contracts](../documents/mapping/overview.md)
- [AutoMapper adapter](../documents/mapping/automapper.md)
- [Mapster adapter](../documents/mapping/mapster.md)
