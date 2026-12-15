# Traits

A trait is a reusable group of fields. The generator emits each trait as a `public interface`
named `I{TraitName}`. Entities and other traits compose a trait through a `Use` declaration or a
base list.

## Syntax

```text
Trait <Name> [: <bases>] {
    [Note ...]
    [Use <trait-names>]
    [Fields]
}
```

A trait body holds notes, `Use` declarations, and fields. `Object` blocks, `Index` declarations,
and `Enum` declarations are entity-only.

## Composition

A base list is equivalent to a `Use` declaration. `EntityGenerator.GenerateUses` collects names
from both `Uses` and `Bases`. For a trait named `Marker` in the same document, `LocalTraitResolver`
accepts both `Marker` and the generated interface spelling `IMarker`. Matching is ordinal, and both
spellings resolve to the canonical emitted name `IMarker`. Emission deduplicates by that name, while
property traversal uses the same canonical key for visited traits, including transitive trait walks.

Other base names are emitted as written. A consuming entity walks its local trait graph and
checks imported C# interfaces as described in [Entities](entities.md#composition).

```text
Trait Identifier { guid uid }
Trait Timestamp { timestamp? create_time }

Trait Entity : Identifier, Timestamp {}
Trait Auditable { Use Identifier, Timestamp }
```

`IEntity` and `IAuditable` both extend `IIdentifier` and `ITimestamp`. Use the base-list or the
`Use` form for a given declaration.

## Emission

`TraitGenerator` emits a `public interface I{Name}`. Each field becomes a
`public <CLRType> <PascalCaseName> { get; set; }` property. Base and `Use` names that resolve to
known traits appear as base interfaces.

Entities recursively implement local trait fields and inherited trait fields. Equivalent DSL
type aliases share one property; incompatible declarations produce `SKM001`. Entity `Use` also
supports external C# interface contracts; see [Entities](entities.md#composition).


```text
Namespace My.Models

Trait Identifier {
    long id [primary key]
}

Trait Timestamp {
    timestamp? create_time
    timestamp? update_time
}
```

```csharp
namespace My.Models {
    public interface IIdentifier {
        public System.Int64 Id { get; set; }
    }
}

namespace My.Models {
    public interface ITimestamp {
        public System.DateTimeOffset? CreateTime { get; set; }
        public System.DateTimeOffset? UpdateTime { get; set; }
    }
}
```

## See also

- [Entities](entities.md) — how entities compose traits
- [Runtime entity traits](../documents/entity/traits.md): framework behavior bound to specific CLR interfaces. A generated trait with the same shape is a separate interface.
