# Modeling

The Schemata Modeling Language (SKM) defines entities, traits, and enums in `.skm` files.
`Schemata.Modeling.Generator` is a Roslyn incremental source generator that parses each
`.skm` file at build time and emits C#.

## What the generator emits

`DocumentGenerator` walks the parsed document and emits three declaration kinds:

| Declaration | Generated C#                                                                                 |
| ----------- | -------------------------------------------------------------------------------------------- |
| `Entity` | `public record`; declared/local-trait fields emit `get; set;`, imported interface properties follow their required accessors |
| `Trait` | `public interface I{Name}` with mutable `get; set;` properties |
| `Enum`      | `public enum` with one member per value                                                      |

`Object` blocks (Views), `Index` declarations (Pointers), field options, and field properties are
parsed into the AST but produce no projection classes, indexes, validation, or persistence mapping.
`DocumentGenerator.Generate` invokes only enum, trait, and entity generation. Views have no generated
type inference or expression evaluation. Pointers have no generated index names or database effect.

Sources: `generators/Schemata.Modeling.Generator/Generators/DocumentGenerator.cs`,
`EntityGenerator.cs`, `InterfaceProperties.cs`, and `TraitGenerator.cs`.

An entity can also implement properties from accessible, closed C# interfaces. See
[Composition](entities.md#composition) for how the generator resolves these contracts.

## Document structure

An `.skm` file is an optional namespace declaration followed by any number of top-level
declarations:

```text
Namespace My.Project.Models

Trait Identifier {
    guid uid [primary key]
}

Entity Student : Identifier {
    string full_name [not null]
    int age
}

Enum EnrollmentStatus {
    Draft
    Enrolled
    Graduated
}
```

The `Namespace` declaration, when present, is the first declaration in the file. Keywords are
case-insensitive (`Entity`, `entity`, `ENTITY` are equivalent). Comments use `//` for a line
and `/* */` for a block.

## Activating the generator

Install [Schemata.Modeling.Generator](https://www.nuget.org/packages/Schemata.Modeling.Generator)
in the C# project that owns the models. The Business Complex and Module Complex targets also
package the analyzer. Add each model to the consuming project as an `AdditionalFiles` item;
`Generator.Initialize` selects paths ending in lowercase `.skm`.

```xml
<ItemGroup>
  <AdditionalFiles Include="Models.skm" />
</ItemGroup>
```

## Diagnostics

| Code | Cause and scope |
| --- | --- |
| `SKM001` | Invalid entity interface contract: unresolved, open, inaccessible or unsupported interface, cyclic local composition, or conflicting fields or properties. The affected entity record is skipped. |
| `SKM002` | Unreadable input or rejected document syntax. An unknown field, view or index option points to the start of the option; ordinary parse failures use the file start. The document is skipped. |
| `SKM003` | An enum assignment is not a decimal integer in the `Int32` range. The invalid enum is skipped. |

`InterfaceProperties.cs` and `DocumentGenerator.cs` receive the file-start location for contract
and enum diagnostics; the messages name the entity or the enum and value.

## Language reference

| Topic                         | Description                                        |
| ----------------------------- | -------------------------------------------------- |
| [Types](types.md)             | Built-in type tokens, nullable types, custom types |
| [Fields](fields.md)           | Field syntax, options, properties, notes           |
| [Traits](traits.md)           | Reusable field groups, interface emission          |
| [Entities](entities.md)       | Entity definitions, composition, nested members    |
| [Enums](enums.md)             | Named constant types, value assignment             |
| [Objects](objects.md)         | `Object` projection blocks (parsed, not emitted)   |
| [Expressions](expressions.md) | Literals, function calls, references               |
| [Grammar](grammar.md)         | Parser rules and language boundaries              |
