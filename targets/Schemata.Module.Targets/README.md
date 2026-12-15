# Schemata Module

Schemata Module packages let a .NET library contribute services, middleware and endpoints to an ASP.NET Core application. A catalog module can own its routes and service registrations while the host decides which modules to include.

## Choose a variant

Use one of these packages in a .NET 10 or .NET 11 library:

| Package | Contents |
| --- | --- |
| `Schemata.Module.Targets` | ASP.NET Core framework reference, `Schemata.Abstractions`, advice generator and module build assets |
| `Schemata.Module.Persisting.Targets` | Base contents plus `Schemata.Entity.Repository` |
| `Schemata.Module.Complex.Targets` | Persisting contents, SKM, Authorization, Identity, Mapping and Security contracts, and FluentValidation integration |

## Add a module

Create a library in an empty directory:

```shell
dotnet new classlib -n Catalog
cd Catalog
dotnet add package --prerelease Schemata.Module.Targets
```

Add `CatalogModule.cs`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Schemata.Abstractions.Modular;

public sealed class CatalogModule : ModuleBase
{
    public void ConfigureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/catalog", () => "Catalog");
    }
}
```

## Load the module

From the directory containing `Catalog`, create a sibling web project and add the module reference:

```shell
dotnet new web -n Store
cd Store
dotnet add package --prerelease Schemata.Application.Modular.Targets
dotnet add reference ../Catalog/Catalog.csproj
```

Replace the host's `Program.cs`:

```csharp
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
builder.UseSchemata(schema =>
{
    schema.UseRouting();
    schema.UseModular();
});

var app = builder.Build();
app.Run();
```

Run `dotnet run` from `Store` and request `/catalog` at the host's listening address. The route belongs to `CatalogModule`; the host only selects the module runtime.

The host build records module names as assembly attributes. The default provider loads each named assembly and selects its first concrete `IModule`. Keep one entry type per module. The default runner calls public `ConfigureServices` methods by `Order`, then `ConfigureApplication` and `ConfigureEndpoints` by `Priority`. Implement only the hooks the module needs.

## Related packages and documentation

- [Schemata.Modular](https://www.nuget.org/packages/Schemata.Modular) supplies the runtime used by the Modular and Complex application targets.
- [Business targets](https://www.nuget.org/packages/Schemata.Business.Targets) suit libraries that share domain code without startup hooks.
- [Module packaging](https://github.com/Cyprincess/Schemata/blob/master/docs/cookbook/module-packaging.md) covers distribution through NuGet.
- [Module selection](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/modules.md) describes custom providers and runners.
- [Project and feedback](https://github.com/Cyprincess/Schemata/issues)
