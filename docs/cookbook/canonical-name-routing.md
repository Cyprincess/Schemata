# Route a child by canonical name

## What you'll build

A `Book` resource nested under a `Publisher` parent, using the AIP-122 pattern
`publishers/{publisher}/books/{book}`. The HTTP route, list filter, and name resolution all derive from the single
`[CanonicalName]` declaration.

The snippets were traced against the source. Apply them to the prerequisite web project, then exercise the requests in each step.

## Prerequisites

- The Student example from [Getting Started](../guides/getting-started.md) is running.
- The EF Core repository packages from Getting Started are available for the additional `Book` repository.

## Step 1: Declare the entity with the pattern

```csharp
using System;
using Schemata.Abstractions.Entities;

[PrimaryKey(nameof(Uid))]
[CanonicalName("publishers/{publisher}/books/{book}")]
public class Book : ICanonicalName, IIdentifier, ITimestamp
{
    public string?   Publisher     { get; set; }   // parent placeholder
    public string?   Name          { get; set; }   // leaf placeholder -> Name
    public string?   CanonicalName { get; set; }
    public Guid      Uid           { get; set; }
    public DateTime? CreateTime    { get; set; }
    public DateTime? UpdateTime    { get; set; }
    public string?   Title         { get; set; }
}
```

`ResourceNameDescriptor` resolves placeholders by position:

- The last placeholder binds to the entity's `Name` however it is spelled (`books/{book}` and
  `books/{bookId}` both address the resource's own `Name`).
- Every earlier placeholder binds to a property with the same Pascalized name
  (`publisher` → `Publisher`).

The descriptor's `Pattern` is `publishers/{publisher}/books/{book}` and its `CollectionPath` is
`publishers/{publisher}/books`.

## Step 2: Register the resource

Add `public DbSet<Book> Books => Set<Book>();` to the existing `AppDbContext`, which already imports
`Microsoft.EntityFrameworkCore`. In `Program.cs`, use the SQLite context factory from the prerequisite:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

// Inside UseSchemata:
schema.ConfigureServices(services => {
    services.AddRepository<Book, EfCoreRepository<AppDbContext, Book>>();
});

schema.UseResource()
      .MapHttp()
      .Use<Book>();
```

`ResourceControllerConvention` reads `CollectionPath` and sets the HTTP route template to
`~/v1/publishers/{publisher}/books` (a `[ResourcePackage]` prefix would insert `~/v1/{package}/...`). `{publisher}`
becomes a route parameter.

`GET /v1/publishers/acme/books` uses `publishers/acme` when the query supplies no `parent`. The controller
uses `request.Parent ??=` for List, so the route is a default there. On HTTP Create the route overwrites matching
parent properties; that is the binding used below.

## Step 3: Generate the leaf name before canonical-name resolution

Create requests sanitize `Name` and `CanonicalName`, so assign the leaf name in a repository add
advisor before `AdviceAddCanonicalName<Book>` runs:

In `AdviceAddBookName.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class AdviceAddBookName : IRepositoryAddAdvisor<Book>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext       ctx,
        IRepository<Book>   repository,
        Book                entity,
        MutationOptions     options,
        CancellationToken   ct = default)
    {
        if (string.IsNullOrWhiteSpace(entity.Name))
            entity.Name = $"book-{Guid.NewGuid():N}";

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

In `Program.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.Repository.Advisors;

// Inside UseSchemata:
schema.ConfigureServices(services => {
    services.TryAddEnumerable(
        ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Book>, AdviceAddBookName>());
});
```

The custom advisor runs before the canonical-name advisor. It chooses the leaf without replacing a
value already supplied by trusted application code.

## Step 4: Create a book and inspect its name

The repository advisor `Schemata.Entity.Repository.Advisors.AdviceAddCanonicalName<T>` runs during the add
pipeline. It calls `ResourceNameDescriptor.Resolve(entity)`, which reads each placeholder's property:

```text
publishers/{publisher}/books/{book}
            entity.Publisher    entity.Name
```

The result is stored in `entity.CanonicalName`. If `entity.Name` is empty when `Resolve` runs, it throws
`ValidationException` with field `name` and reason `NOT_EMPTY`.

Apply the new `Book` table schema, or recreate the prerequisite database if it holds only sample data.
Start the app and create a book. The `name` in the response should start with `publishers/acme/books/book-`.

```shell
curl -i http://localhost:5000/v1/publishers/acme/books \
     -H 'Content-Type: application/json' \
     -d '{"title":"Les Misérables","publisher":"ignored"}'
curl -i http://localhost:5000/v1/publishers/acme/books
```

## Step 5: Parse a canonical name back to its parts

```csharp
using Schemata.Common;

var descriptor = ResourceNameDescriptor.ForType<Book>();
var result     = descriptor.ParseCanonicalName("publishers/acme/books/les-miserables");
// result.Value.ParentValues = { "publisher": "acme" }
// result.Value.LeafName     = "les-miserables"
```

Expect a non-null tuple for the example. A segment-count or literal mismatch, or a blank placeholder, returns `null`.

`ParentOf("publishers/acme/books/les-miserables")` returns `"publishers/acme"`. It validates collection
literals case-insensitively, segment count, and every placeholder against the declared pattern. A root resource
returns `null`; malformed input throws `InvalidArgumentException` with reason `INVALID_NAME`. During missing-target
authorization, `AuthorizeHelper` translates that malformed-parent result to the no-parent policy path, preserving
`PERMISSION_DENIED` when the policy remains undecided.

## Step 6: Optionally list books across parents

Add `[ReadAcross]` from `Schemata.Abstractions.Resource` to `Book` to opt into wildcard parents.
Keep the existing pattern and class body.

`SupportsReadAcross` becomes `true`, and `BuildParentPredicate` skips a `-` parent segment, returning books across
all publishers.

Create another book under a different publisher. Compare `GET /v1/publishers/-/books`, which spans
the parents, with `GET /v1/publishers/acme/books`, which still filters to `acme`.

The same wildcard predicate is available to addressed verbs. If exposing the resource should permit only
wildcard List, reject `-` in the parent of addressed operations through application policy. See
[the read-across caveat](../documents/resource/resource-naming.md#aip-159-reading-across-collections).

## Common pitfalls

- **A placeholder with no matching property.** A pattern segment `{author}` with no `Author` property makes
  `Resolve` throw `MissingFieldException`. Add the property or rename the placeholder.
- **`Name` must be set before the add pipeline runs.** The create sanitize advisor clears `Name` and
  `CanonicalName` from the request, so populate `Name` in a repository add advisor (see
  [Adding a Resource](adding-a-resource.md)).
- **Create and Update take different parent paths.** HTTP Create overwrites the DTO parent properties from
  the route before dispatch. Existing-row Update clears the request parent and preserves the stored parent
  while mapping the other fields.
- **A missing `[CanonicalName]` leaves the resource without a pattern.** `Pattern` is `null`,
  `Collection` and `CollectionPath` are empty, and the CLR type name only feeds the singular and
  plural labels; `Resolve` throws `InvalidOperationException`. The type carries no collection
  addressability.

## See also

- [Resource Naming](../documents/resource/resource-naming.md)
- [Adding a Resource](adding-a-resource.md)
- [Resource Overview](../documents/resource/overview.md)
