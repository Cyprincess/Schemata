# Modular

Move the Student application's persistence registration into a module library. Start with
[Getting started](getting-started.md). The host will keep its middleware, mapper and HTTP
resource configuration while loading the module through a project reference.

## Create the module project

Run these commands in the directory containing `StudentApp`:

```shell
dotnet new classlib -n StudentModule -f net10.0
dotnet add StudentModule/StudentModule.csproj package --prerelease Schemata.Module.Persisting.Targets
dotnet add StudentModule/StudentModule.csproj package --prerelease Schemata.Entity.EntityFrameworkCore
dotnet add StudentModule/StudentModule.csproj package Microsoft.EntityFrameworkCore.Sqlite --version 10.0.16
```

The module targets supply the repository abstraction and discovery build assets. The module
also references the EF Core adapter and SQLite because it owns their registration.

## Move the Student registrations

Move `Student.cs`, `AppDbContext.cs` and `AdviceAddStudentName.cs` from `StudentApp` to
`StudentModule`. Add `namespace StudentModule;` after the imports in each moved file. Add
`StudentsModule.cs` in the library:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Modular;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;

namespace StudentModule;

public sealed class StudentsModule : ModuleBase
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
            .UseEntityFrameworkCore<AppDbContext>(
                (_, options) => options.UseSqlite("Data Source=app.db"));

        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Student>, AdviceAddStudentName>());
    }
}
```

If you configured a repository unit of work or query caching, move the repository builder calls
with the repository registration. Keep shared provider registrations in the host.

## Reference and activate the module

From the directory containing both projects, add the local reference:

```shell
dotnet add StudentApp/StudentApp.csproj reference StudentModule/StudentModule.csproj
```

The host's `Schemata.Application.Complex.Targets` records the module's assembly name during
build. Add `UseModular()` to select the provider that reads that record and the runner that
calls `StudentsModule.ConfigureServices`.

Replace the original `Program.cs` with the version below. The host still initializes the demo
database. Its configuration no longer registers the repository or advisor a second time.

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudentModule;

var builder = WebApplication.CreateBuilder(args)
    .UseSchemata(schema => {
        schema.UseLogging();
        schema.UseRouting();
        schema.UseControllers();
        schema.UseJsonSerializer();
        schema.UseMapster();
        schema.UseModular();
        schema.UseResource().MapHttp().Use<Student>();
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

If you already separated the DTOs, move them with the entity and keep the four-type resource
registration and mapper configuration from [Object mapping](object-mapping.md).

## Verify

Run the app from `StudentApp`:

```shell
dotnet run --no-launch-profile -- --urls http://localhost:5000
```

Repeat the create and list requests from [Getting started](getting-started.md#verify). Creating
and reading the row exercises both the module's advisor and the repository it provides. If the
context factory cannot be resolved, inspect the host's generated assembly-info file under `obj/`
for `ModuleAttribute("StudentModule")`, then check that the host calls `UseModular()`.

## Next steps

- [Package the module for other hosts](../cookbook/module-packaging.md).
- [Scheduling](scheduling.md) shows job registrations that a module can own.

## See also

- [Modules](../documents/modules.md) covers discovery, lifecycle and custom selection.
- [Packages](../documents/packages.md) lists the host and module targets variants.
