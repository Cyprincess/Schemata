# Module packaging

## What you'll build

Package a `MyApp.Catalog` module and load it in a host through a local NuGet feed. The catalog
library owns a health route; the host selects the module runtime.

## Prerequisites

- The SDK, .NET runtime and shell used in [Getting started](../guides/getting-started.md#prerequisites).
- A host project called `StudentApp` from [Getting started](../guides/getting-started.md).
  Its `Schemata.Application.Complex.Targets` package supplies module discovery build assets.
  `Schemata.Application.Modular.Targets` can supply those assets in a smaller host.

## Step 1: Create the module project

Run these commands from the directory containing `StudentApp`:

```shell
dotnet new classlib -n MyApp.Catalog -f net10.0
dotnet add MyApp.Catalog/MyApp.Catalog.csproj package --prerelease Schemata.Module.Targets
```

The base Module Targets variant is enough for an endpoint module. The [package matrix](../documents/packages.md)
compares the additional repository and business contracts in the other variants.

## Step 2: Define the module entry point

Add `CatalogModule.cs` in `MyApp.Catalog`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Schemata.Abstractions.Modular;

namespace MyApp.Catalog;

public sealed class CatalogModule : ModuleBase
{
    public void ConfigureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/catalog/health", () => "ok");
    }
}
```

`ModuleBase` implements `IModule`. The default runner calls public lifecycle methods by name;
this entry point needs only `ConfigureEndpoints`.

## Step 3: Pack and reference the module

From the directory containing both projects, create a local package and restore the host with
that package source alongside NuGet.org:

```shell
dotnet pack MyApp.Catalog/MyApp.Catalog.csproj -o local-packages -p:PackageVersion=1.0.0
dotnet add StudentApp/StudentApp.csproj package MyApp.Catalog --version 1.0.0 --no-restore
dotnet restore StudentApp/StudentApp.csproj \
  --source ./local-packages --source https://api.nuget.org/v3/index.json
```

Leave the project, package and output assembly names as `MyApp.Catalog`. The packed module's
`build/MyApp.Catalog.props` supplies the package name to the host build. The modular host turns
that name into a discovery attribute and the default provider loads the assembly with that name.
For a local project reference instead of a package, follow the [Modular guide](../guides/modular.md).

## Step 4: Enable module discovery

Inside the existing `UseSchemata` callback in `StudentApp/Program.cs`, keep `schema.UseRouting()`
and add `schema.UseModular()`. Keep the other host registrations unchanged. If you already enabled
Modular, keep the existing call.

## Step 5: Verify the loaded endpoint

Build and start the host without restoring again from a different feed:

```shell
dotnet run --project StudentApp/StudentApp.csproj --no-restore --no-launch-profile -- --urls http://localhost:5000
```

In another terminal, request the route:

```shell
curl -i http://localhost:5000/catalog/health
```

Expect HTTP 200 and body `ok`. The host's generated assembly-info source under `obj/` contains a
`Schemata.Abstractions.Modular.ModuleAttribute("MyApp.Catalog")` entry.

## Common pitfalls

- **No discovery attribute.** Check the module package for `build/MyApp.Catalog.props` and
  use a modular Application Targets variant in the host.
- **Package name differs from the assembly name.** Align the names for default package discovery;
  it passes the props file name without its extension to `Assembly.Load`.
- **The assembly loads but owns no route.** Keep one concrete `IModule` with a public
  `ConfigureEndpoints` method in the assembly, and enable routing and `UseModular()` on the host.

## See also

- [Modules](../documents/modules.md) explains the build targets, custom selection, and runtime hooks.
- [Modular guide](../guides/modular.md) moves an existing feature into a module.
