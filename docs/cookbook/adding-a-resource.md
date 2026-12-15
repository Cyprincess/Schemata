# Add a resource

## What you'll build

A `Course` resource exposed over both HTTP REST and gRPC with separate request, detail, and summary DTOs. You'll
see how the four type parameters collapse rightward, how `[Resource]` lets registration name the entity alone,
and how `[HttpResource]` and `[GrpcResource]` select transports.

The snippets were traced against the prerequisite application. Keep its web host and existing Student wiring.

## Prerequisites

- The Student example from [Getting Started](../guides/getting-started.md) is running.
- NuGet packages: `Schemata.Resource.Foundation`, `Schemata.Resource.Http`, `Schemata.Resource.Grpc`,
  and `Schemata.Mapping.Mapster`.

## Step 1: Define the entity and DTOs

All four classes implement `ICanonicalName`. `[Resource<TEntity>]` uses the entity for every role.
Name all four types when the request, detail, and summary differ.

```csharp
using System;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

[PrimaryKey(nameof(Uid))]
[Resource<Course, CourseRequest, CourseDetail, CourseSummary>]
[CanonicalName("courses/{course}")]
public class Course : ICanonicalName, IIdentifier, ITimestamp, ISoftDelete
{
    public string?         Name          { get; set; }
    public string?         CanonicalName { get; set; }
    public Guid            Uid           { get; set; }
    public DateTime?       CreateTime    { get; set; }
    public DateTime?       UpdateTime    { get; set; }
    public DateTime?       DeleteTime    { get; set; }
    public DateTime?       PurgeTime     { get; set; }
    public string?         Title         { get; set; }
    public int             Credits       { get; set; }
}

public class CourseRequest : ICanonicalName        // create and update
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? Title         { get; set; }
    public int     Credits       { get; set; }
}

public class CourseDetail : ICanonicalName          // single-resource reads
{
    public string?   Name          { get; set; }
    public string?   CanonicalName { get; set; }
    public string?   Title         { get; set; }
    public int       Credits       { get; set; }
    public DateTime? CreateTime    { get; set; }
    public DateTime? UpdateTime    { get; set; }
}

public class CourseSummary : ICanonicalName         // list items
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? Title         { get; set; }
}
```

## Step 2: Supply the leaf name on create

The create pipeline sanitizes server-managed fields, clearing `Name` and `CanonicalName` from the request so a
client cannot inject them. Because `[CanonicalName]` needs a non-null `Name`, add a repository add advisor that
assigns one (the same pattern Getting Started uses for `Student`):

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class CourseNameAdvisor : IRepositoryAddAdvisor<Course>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext       ctx,
        IRepository<Course> repository,
        Course              entity,
        MutationOptions     options,
        CancellationToken   ct = default) {
        if (string.IsNullOrWhiteSpace(entity.Name))
            entity.Name = $"course-{Guid.NewGuid():N}";

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

## Step 3: Expose Course over HTTP

Add `[HttpResource]` from `Schemata.Abstractions.Resource` to `Course`, and add
`public DbSet<Course> Courses => Set<Course>();` to the existing `AppDbContext` that imports
`Microsoft.EntityFrameworkCore`. In `Program.cs`, keep the existing SQLite context factory and add
the repository and name advisor:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;

// Inside UseSchemata:
schema.ConfigureServices(services => {
    services.AddRepository<Course, EfCoreRepository<AppDbContext, Course>>();
    services.TryAddEnumerable(
        ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Course>, CourseNameAdvisor>());
});

schema.UseMapping()
      .UseMapster()
      .Map<Course, CourseDetail>()
      .Map<Course, CourseSummary>()
      .Map<CourseRequest, Course>();

schema.UseResource()
      .MapHttp()
      .Use<Course, CourseRequest, CourseDetail, CourseSummary>();
```

`SchemataHttpResourceFeature` synthesizes a `ResourceController<Course, CourseRequest, CourseDetail, CourseSummary>`.
`ResourceControllerConvention` sets the route from `CollectionPath`, giving `/v1/courses` and `/v1/courses/{name}`.

## Step 4: Expose the same resource over gRPC

Keep `[HttpResource]` and add `[GrpcResource]` to `Course`. Replace the existing `UseResource()` chain
with the following. `AddResource<Course>()` reads the type roles from `[Resource<...>]`:

```csharp
// Inside UseSchemata, with the Program.cs imports above:
schema.UseResource()
      .MapHttp()
      .MapGrpc()
      .AddResource<Course>();
```

The gRPC feature maps `CourseService` with `ListCourses`, `GetCourse`, `CreateCourse`,
`UpdateCourse`, and `DeleteCourse`. Configure an HTTP/2 listener for the adapter using
[the gRPC guide](../guides/grpc-transport.md).

## Step 5: Verify the registered resource

Apply the schema for the new table, or recreate the SQLite database if it only holds disposable
sample data. Run the sample HTTP host and create a Course:

```shell
curl -i http://localhost:5000/v1/courses \
     -H 'Content-Type: application/json' \
     -d '{"title":"Relational Design","credits":3}'
curl -i http://localhost:5000/v1/courses
```

Expect `201 Created` and a detail with a `name` that starts with `courses/course-`. List should
use `courses` as the repeated field and return the summary without `credits`. On gRPC, call
`GetCourse` with that full `name` and expect the corresponding `CourseDetail`; inspect reflection
for the package-qualified service name.

## Common pitfalls

- **A DTO missing `ICanonicalName`.** All four type parameters must implement it; the handler maps `Name` and
  `CanonicalName` between them.
- **`[Resource<TEntity>]` collapses all four slots to `TEntity`.** Convenient for prototyping, but the same type
  then serves persistence, requests, and responses. Add separate DTOs before exposing the API publicly.
- **Host adapters and resource selectors are separate.** `MapHttp()` and `MapGrpc()` on the host builder enable
  the features. `[HttpResource]`, `[GrpcResource]`, or an explicit endpoint selection restrict an individual
  resource. An unrestricted registration uses every enabled adapter.
- **Decorating an entity does not register it.** `[Resource<...>]` supplies the type roles; the entity still has to
  reach `AddResource<T>()` or `Use<...>()`. An entity that never does has no endpoints, and `IResourceTypeResolver`
  cannot resolve it by name.
- **Two resources cannot share a canonical pattern or leaf collection.** Registration rejects the second resource
  because `IResourceTypeResolver` maps a name to one entity type. Pattern identity ignores literal case and
  placeholder spelling, so `students/{student}` collides with `Students/{id}`; the leaf collection collides across
  parents, so `students/{student}` collides with `schools/{school}/students/{student}`. To expose the second
  resource under a different collection, declare that collection in a host-defined type's `[CanonicalName]` and
  register the host type with `Use<TEntity, ...>()`.

## See also

- [Resource Overview](../documents/resource/overview.md)
- [HTTP Transport](../documents/resource/http-transport.md)
- [gRPC Transport](../documents/resource/grpc-transport.md)
- [Canonical Name Routing](canonical-name-routing.md)
