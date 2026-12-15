# Schemata Modeling Generator

Generate C# entity records, reusable trait interfaces, and enums from `.skm` files at build time.

## Install and add a model

Use a C# project with a current .NET SDK. Install the analyzer package in the project that will
own the generated types:

```shell
dotnet add package Schemata.Modeling.Generator --prerelease
```

The [Business Complex Targets](https://www.nuget.org/packages/Schemata.Business.Complex.Targets) and [Module Complex Targets](https://www.nuget.org/packages/Schemata.Module.Complex.Targets) packages also contain the analyzer. If you already use one, skip the separate package reference.

Create `Catalog.skm` in the project and register it as a compiler input in the project file:

```xml
<ItemGroup>
  <AdditionalFiles Include="Catalog.skm" />
</ItemGroup>
```

Use a lowercase `.skm` extension. Add this model to `Catalog.skm`:

```text
Namespace Catalog.Models

Trait Identifier {
    guid uid
}

Enum BookStatus {
    Draft = 0
    Published = 1
}

Entity Book : Identifier {
    string title
    string? author
    BookStatus status
}
```

The next build compiles `Catalog.Models.IIdentifier`, `BookStatus`, and `Book` into the project assembly. Add a C# file in the same project to consume them:

```csharp
using System;
using Catalog.Models;

public static class CatalogExample
{
    public static Book Create(Guid uid) => new() {
        Uid = uid,
        Title = "The Left Hand of Darkness",
        Status = BookStatus.Published,
    };
}
```

To inspect the generated `.g.cs` files on disk, set `<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>` in a project `PropertyGroup`. Otherwise the build compiles the generated source without writing these files to the default intermediate directory. Do not include a disk copy of the generated files in the project's `Compile` items.

## Model declarations and limits

- `Namespace` is optional and, when supplied, goes first. Keywords are case-insensitive. Declaration names and external CLR names retain their casing; a field such as `publication_year` becomes `PublicationYear`.
- `Trait Identifier` emits `IIdentifier`. Use `Entity Book : Identifier` or put `Use Identifier` inside the entity to implement it. Local trait resolution is per file; use `Identifier` or `IIdentifier` in that file. You can also compose accessible, closed C# interfaces visible to the consuming compilation. Use fully qualified names for external contracts.
- A field type can be a built-in token such as `string`, `long`, `guid`, or `timestamp`, or a C# type name such as `BookStatus`. Add `?` for nullable fields; `timestamp` maps to `System.DateTimeOffset`.
- `Object` blocks, `Index` declarations, field options and field metadata are parsed only. `[primary key]` and `{ Length 500 }` do not configure a database or validation. Define mappings, request and response DTOs, resource registration, and resource names in your application.

## Troubleshoot a build

| Diagnostic | What to check |
| --- | --- |
| `SKM001` | An entity's trait composition or imported interface cannot be implemented. Check that the interface is accessible and closed, required members are supported instance properties, and fields agree in type, nullability, and accessor requirements. |
| `SKM002` | The model could not be parsed. Check declaration syntax, trailing input, and unknown options. The diagnostic points at the start of an unknown option when its position is available. |
| `SKM003` | An enum assignment is not a decimal integer in the `Int32` range. Use an integer or omit the assignment for automatic numbering. |

## See also

- [SKM reference](https://github.com/Cyprincess/Schemata/blob/master/docs/modeling/overview.md)
- [Type mappings](https://github.com/Cyprincess/Schemata/blob/master/docs/modeling/types.md)
- [Grammar](https://github.com/Cyprincess/Schemata/blob/master/docs/modeling/grammar.md)
- [Project and package selection](https://github.com/Cyprincess/Schemata)