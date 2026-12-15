# Schemata Business

Schemata Business packages provide the contracts for a shared .NET business library. An order model, its validation rules and its pricing policy can live in one assembly used by a web application and a background worker. The host selects runtime providers and registers features.

## Choose a variant

Target .NET 10 or .NET 11 and select one package for the library.

| Package | Use it when the library needs |
| --- | --- |
| `Schemata.Business.Targets` | `Schemata.Abstractions` and the advice generator |
| `Schemata.Business.Persisting.Targets` | The base package contents plus `Schemata.Entity.Repository` |
| `Schemata.Business.Complex.Targets` | The Persisting contents, the SKM generator, and Authorization, Identity, Mapping and Security contracts |

## Define a domain model

Create a library in an empty directory. This example uses the Persisting variant so the library can also define operations against `IRepository<TEntity>`.

```shell
dotnet new classlib -n Catalog.Business
cd Catalog.Business
dotnet add package --prerelease Schemata.Business.Persisting.Targets
```

Add `Product.cs`:

```csharp
using System;
using Schemata.Abstractions.Entities;

namespace Catalog.Business;

[CanonicalName("products/{product}")]
public sealed class Product : IIdentifier, ICanonicalName
{
    public Guid Uid { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public decimal UnitPrice { get; set; }
}
```

`Uid` identifies the stored instance. `Name` is the local identifier the application supplies, such as `coffee`. On the standard repository add path, the canonical-name advisor resolves the pattern to `products/coffee`. The attribute declares the pattern; constructing a `Product` alone does not run the advisor.

## Connect the library to a host

Reference `Catalog.Business.csproj` from the application or module. Register the storage provider and repository there. Publishing HTTP or gRPC operations is a separate host decision, so a worker can use the same domain model without exposing an endpoint.

Choose Complex instead if the project compiles `.skm` files. It references `Schemata.Mapping.Skeleton`; select the mapping implementation in the host. Add a direct reference to `Schemata.Resource.Skeleton` if the library uses its contracts.

## Related packages and documentation

- [Application targets](https://www.nuget.org/packages/Schemata.Application.Targets) provide the ASP.NET Core host dependencies.
- [Module targets](https://www.nuget.org/packages/Schemata.Module.Targets) let a library contribute its own startup hooks.
- [Repository providers](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/repository/providers.md) compares the storage adapters.
- [Package composition](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/packages.md) lists the exact contents of each variant.
- [SKM setup](https://github.com/Cyprincess/Schemata/blob/master/docs/modeling/overview.md) explains model inputs and generated C#.
- [Project and feedback](https://github.com/Cyprincess/Schemata/issues)
