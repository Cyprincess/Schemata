# Entities

The generator emits each entity as a `public record` with auto-properties for its fields and
required property contracts composed through `Use`.

Resource registration and request, detail, and summary types are separate from generation. See
[Resource overview](../documents/resource/overview.md) for the runtime setup.

## Syntax

```text
Entity <Name> [: <bases>] {
    [Note ...]
    [Use <trait-names>]
    [Enum declarations]
    [Trait declarations]
    [Object blocks]
    [Index declarations]
    [Field declarations]
}
```

Members may appear in any order.

## Members

| Member   | Emitted                           |
| -------- | --------------------------------- |
| `Note`   | No                                |
| `Use`    | Interface base list and required properties |
| `Enum`   | Yes (inline, via `EnumGenerator`) |
| `Trait`  | No                                |
| `Object` | No (stored as a `View` node)      |
| `Index`  | No (stored as a `Pointer` node)   |
| Field    | Yes                               |

Nested `Trait` declarations are inert. They do not enter the document's trait collection, emit an
interface, or satisfy local trait resolution.

## Composition

Entities use the same `Use` and base-list syntax as traits. `EntityGenerator.GenerateUses`
collects names from `Uses` and `Bases`, and `LocalTraitResolver` resolves either `Marker` or
`IMarker` to a document trait's emitted `IMarker` interface. Ordinal matching keeps `marker` and
`Imarker` external names. Canonical interface names and visited-trait keys collapse duplicate and
transitive references to one contract.

```text
Entity Student : Entity, SoftDelete {
    // equivalent to: Use Entity, SoftDelete
}
```

`Use` can name an accessible closed C# interface from the consuming compilation:

```text
Namespace My.Models
Entity AuditRow {
    Use Schemata.Abstractions.Entities.ITimestamp
}
```

With `Schemata.Abstractions` referenced, this emits nullable `System.DateTime` properties named
`CreateTime` and `UpdateTime`. The generator resolves external interface names in the generated
namespace. A closed generic interface can use nullable, array or nested generic type arguments.
Interface property types, nullability and required accessors come from Roslyn symbols. A compatible
explicit field can satisfy an imported property unless the property requires `init`. Inherited
properties are deduplicated, and default interface implementations stay on the interface.

Required methods, events, indexers, static abstract members, and types that cannot be stored in a
record are unsupported. See [Diagnostics](overview.md#diagnostics) for failure behavior.
Property synthesis assigns no resource names and performs no timestamp updates.

## Emission

`EntityGenerator` emits a `public record` whose name matches the entity name. Each field becomes
a `public <CLRType> <PascalCaseName> { get; set; } = <default>;` property:

- Non-nullable `string` defaults to `string.Empty`.
- Nullable fields default to `null`.
- Every other field defaults to `default`.

Nested `Enum` declarations are emitted inline before the entity's fields.

```text
Namespace My.Models

Trait Identifier {
    long id [primary key]
}

Entity Student : Identifier {
    string full_name [not null]
    int age
}
```

```csharp
namespace My.Models {
    public record Student : IIdentifier {
        public System.Int64 Id { get; set; } = default;
        public System.String FullName { get; set; } = string.Empty;
        public System.Int32 Age { get; set; } = default;
    }
}
```

## Index and Object members

`Index col1 col2 [options]` is stored as a `Pointer` node and `Object name { ... }` as a `View`
node on the entity. Both record intent for tooling and produce no C# output.

```text
Entity Post {
    Enum Status {
        Draft
        Published
        Archived
    }

    long user_id [b tree]
    long category_id
    Status status { Default 'Draft' }
    string title [not null] { Length 500 }
    text body

    Index user_id [b tree]
    Index user_id category_id [unique]

    Object response {
        id
        title
        body
        status
    }
}
```

## See also

- [Traits](traits.md) — trait composition and interface emission
- [Objects](objects.md) — `Object` block syntax
