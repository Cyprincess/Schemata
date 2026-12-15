# Concurrency and Freshness

Add optimistic concurrency to the `Student` API from [Object Mapping](object-mapping.md). The repository's version check protects the database write; the Resource `etag` lets a client make a request conditional on the version it read.

## Add a version to the entity and detail

Replace `Student.cs` with the versioned entity:

```csharp
using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;

[PrimaryKey(nameof(Uid))]
[CanonicalName("students/{student}")]
public class Student : IIdentifier, ICanonicalName, ITimestamp, ISoftDelete, IConcurrency
{
    public string? FullName { get; set; }
    public int Age { get; set; }
    public Guid Uid { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime { get; set; }

    [ConcurrencyCheck]
    public Guid Timestamp { get; set; }
}
```

Replace `StudentDetail.cs` so the default tag provider can read the version from the mapped detail. `[JsonIgnore]` keeps the stamp internal on the generated JSON and gRPC surfaces; the Resource wrapper publishes the derived tag instead.

```csharp
using System;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

public record StudentDetail : ICanonicalName, IFreshness, ITimestamp, IConcurrency
{
    public string? FullName { get; set; }
    public int Age { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag { get; set; }
    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }

    [JsonIgnore]
    public Guid Timestamp { get; set; }
}
```

Keep the `Student` to `StudentDetail` mapping and the `IFreshness` implementation on `StudentRequest`. Use a new SQLite file for this tutorial so `EnsureCreatedAsync()` creates the schema with the new column. For an existing database, apply your application's schema change instead.

## Use the tag on a write

Start the app with `dotnet run`. In a shell with `curl` and `jq`, create a student and capture the values returned by the server:

```shell
base=http://localhost:5000/v1
student=$(curl -fsS "$base/students" \
  -H 'Content-Type: application/json' \
  -d '{"full_name":"Alice","age":20}')
name=$(printf '%s\n' "$student" | jq -er '.name')
etag=$(printf '%s\n' "$student" | jq -er '.etag')
```

Send the exact tag in the JSON body or use the `etag` query parameter. The `update_mask` keeps this example from replacing other fields when the DTO omits them:

```shell
patch=$(jq -cn --arg tag "$etag" '{age:21,update_mask:"age",etag:$tag}')
curl -fsS -X PATCH "$base/$name" \
  -H 'Content-Type: application/json' \
  -d "$patch"
```

## Verify

The successful PATCH should return age `21` and a new `etag`. Send the same body with the original tag again and inspect the status; it should be HTTP `409` (`ABORTED`, reason `CONCURRENCY_MISMATCH`). Use the current tag from the response or a fresh Get for later updates.

The tag check runs before writing. EF Core independently compares the loaded concurrency version at save, when `[ConcurrencyCheck]` is configured. The repository rotates the token and a competing write rejected by the database also surfaces as `409`.

The generated controller also accepts `If-Match` as a fallback tag input. Schemata compares its raw value to the weak resource tag (`W/"..."`). This is not [RFC 9110 conditional-request evaluation](https://www.rfc-editor.org/rfc/rfc9110#section-13.1.1), which uses strong comparison for `If-Match`. Prefer the resource `etag` input for this API. If you omit the tag, the default advisor skips the client precondition; the database guard still protects the read-to-write interval.

## Next steps

- [Filtering and pagination](filtering-and-pagination.md) for collection reads.
- [Validation](validation.md) to add checks to the request DTO.

## See also

- [Update pipeline](../documents/resource/update-pipeline.md) for masks, validation-only requests and write ordering.
- [Traits](../documents/entity/traits.md) for the entity contracts.
