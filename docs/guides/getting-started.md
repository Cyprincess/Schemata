# Getting started

This guide builds a Student CRUD API with auto-generated HTTP endpoints. By the end you have a
running application that creates, lists, reads, updates, and soft-deletes students.

## Prerequisites

- .NET SDK 11.0.101 and ASP.NET Core runtime 10.0.16, matching the repository's `global.json`
- An empty working directory and a shell with `curl`

## Create the project

```shell
dotnet new web -n StudentApp -f net10.0
cd StudentApp
dotnet add package --prerelease Schemata.Application.Complex.Targets
dotnet add package --prerelease Schemata.Entity.EntityFrameworkCore
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version 10.0.16
```

`Schemata.Application.Complex.Targets` bundles the core framework, the repository abstraction,
Mapster, resource services, identity, and validation. The persistence provider is a separate
choice: `Schemata.Entity.EntityFrameworkCore` adapts the repository to EF Core, and the SQLite
package supplies the database driver used in this guide.

## Define the entity

Create `Student.cs`. Implement the trait interfaces for the capabilities you want:

```csharp
using System;
using Schemata.Abstractions.Entities;

[PrimaryKey(nameof(Uid))]
[CanonicalName("students/{student}")]
public class Student : IIdentifier, ICanonicalName, ITimestamp, ISoftDelete
{
    public string? FullName { get; set; }
    public int     Age      { get; set; }

    // IIdentifier
    public Guid Uid { get; set; }

    // ICanonicalName
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }

    // ITimestamp
    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }

    // ISoftDelete
    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime  { get; set; }
}
```

Each trait enables behavior through built-in repository advisors:

| Trait            | Behavior                                                                                   |
| ---------------- | ------------------------------------------------------------------------------------------ |
| `IIdentifier`    | Provides a `Uid`; the repository assigns a GUID when the field is empty                  |
| `ICanonicalName` | Provides `Name` (short identifier) and `CanonicalName` (relative resource name)           |
| `ITimestamp`     | Sets `CreateTime` on add and `UpdateTime` on update                                        |
| `ISoftDelete`    | Sets `DeleteTime` on delete instead of removing the row; queries exclude soft-deleted rows |

`[CanonicalName("students/{student}")]` defines the resource-name pattern: `students` is the
collection segment (the HTTP route prefix) and `{student}` is a variable resolved from the entity's
`Name` property.

## Create the DbContext

Create `AppDbContext.cs`:

```csharp
using Microsoft.EntityFrameworkCore;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Student> Students => Set<Student>();
}
```

The Schemata `[PrimaryKey(nameof(Uid))]` on `Student` supplies the EF model's primary key through
the model customizer installed by `UseEntityFrameworkCore<AppDbContext>()`.

## Create the name advisor

The resource pipeline clears client-supplied identity fields on create. Save the following code
as `AdviceAddStudentName.cs` to supply the application's short name before the repository derives
the canonical name:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class AdviceAddStudentName : IRepositoryAddAdvisor<Student>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        ctx,
        IRepository<Student> repository,
        Student              entity,
        MutationOptions      options,
        CancellationToken    ct = default)
    {
        if (entity.Uid == Guid.Empty)
            entity.Uid = Guid.NewGuid();

        if (string.IsNullOrWhiteSpace(entity.Name))
            entity.Name = entity.Uid.ToString("N");

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

`Guid.NewGuid()` produces a UUID v4 on both target frameworks. The built-in
`AdviceAddIdentifier` uses the same API for an empty `Uid`; this consumer-owned advisor sets it
early because its chosen resource-name policy uses that UID. `Order = 0` precedes the built-in
identifier advisor at 90,000,000 and canonical-name derivation at 120,000,000.

## Configure the application

Replace `Program.cs`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;

var builder = WebApplication.CreateBuilder(args)
    .UseSchemata(schema => {
        schema.UseLogging();
        schema.UseRouting();
        schema.UseControllers();
        schema.UseJsonSerializer();
        schema.UseMapster();

        schema.ConfigureServices(services => {
            services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
                .UseEntityFrameworkCore<AppDbContext>(
                    (_, opts) => opts.UseSqlite("Data Source=app.db"));

            services.TryAddEnumerable(
                ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Student>, AdviceAddStudentName>());
        });

        schema.UseResource()
              .MapHttp()
              .Use<Student>();
    });

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
    await using var context = await factory.CreateDbContextAsync();
    await context.Database.EnsureCreatedAsync();
}

app.Run();
```

The key pieces:

- `UseSchemata` registers Schemata services and middleware on the `WebApplicationBuilder`.
- `UseJsonSerializer()` configures snake_case names and writes `long` values as strings.
- `UseMapster()` installs `ISimpleMapper`, which the resource handler needs even when its entity
  and DTOs use the same CLR type.
- `AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()` registers the closed-generic
  EF Core repository for `Student` and adds the built-in advisors (timestamp, concurrency,
  canonical name, validation, uniqueness, soft-delete). Each entity type takes its own
  registration call.
- `UseEntityFrameworkCore<AppDbContext>(...)` registers an `IDbContextFactory<AppDbContext>` for the
  chosen provider.
- `UseResource().MapHttp().Use<Student>()` exposes the entity as HTTP endpoints.

`Use<Student>()` is shorthand for `Use<Student, Student, Student, Student>()` — the entity type
fills all four type parameters (entity, request, detail, summary).

## Verify

```shell
dotnet run --no-launch-profile -- --urls http://localhost:5000
```

These endpoints are now available:

| Method | Path | Operation |
| --- | --- | --- |
| `GET` | `/v1/students` | List students |
| `POST` | `/v1/students` | Create a student |
| `GET` | `/v1/students/{name}` | Get a student by name |
| `PATCH` | `/v1/students/{name}` | Update a student |
| `DELETE` | `/v1/students/{name}` | Soft-delete a student |

The demo leaves these endpoints unauthenticated. Configure
[resource security](../documents/security.md) before exposing a resource to untrusted callers.

In another terminal, create a student:

```shell
curl -i http://localhost:5000/v1/students \
  -H 'Content-Type: application/json' \
  -d '{"full_name":"Alice","age":20}'
```

Expect HTTP 201 and a JSON `name` of the form `students/<id>`. Copy that value into `STUDENT_NAME`
and use it for the remaining requests:

```shell
STUDENT_NAME='students/<id>'
curl http://localhost:5000/v1/students
curl "http://localhost:5000/v1/$STUDENT_NAME"
curl -X PATCH "http://localhost:5000/v1/$STUDENT_NAME" \
  -H 'Content-Type: application/json' \
  -d '{"age":21}'
curl -i -X DELETE "http://localhost:5000/v1/$STUDENT_NAME"
curl http://localhost:5000/v1/students
```

The list's `students` array includes the new row, and the update returns `age: 21`. The soft
delete returns the resource with `delete_time` populated and removes it from the default list.
This tutorial uses one CLR type throughout; the Object mapping guide separates the request from
the entity and makes fields optional for partial updates.

## Next steps

- [Unit of Work](unit-of-work.md) — wrap batch mutations in a transaction
- [Object Mapping](object-mapping.md) — split request and response DTOs
- [Concurrency and Freshness](concurrency-and-freshness.md) — optimistic concurrency and ETags
- [Filtering and Pagination](filtering-and-pagination.md) — filter and page the student list

## See also

- [Traits](../documents/entity/traits.md) — the complete trait interface reference
- [Mutation Pipeline](../documents/repository/mutation-pipeline.md) — advisor execution order
- [Resource Overview](../documents/resource/overview.md) — the four type parameters and handler stages
