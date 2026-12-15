# Resource naming

`Schemata.Common.ResourceNameDescriptor` parses and caches AIP-122 resource-name patterns and resolves, parses,
and builds canonical names. Every resource entity implements `ICanonicalName`; a hierarchical resource also
carries a `[CanonicalName("...")]` pattern.

## Where the code lives

| Package                 | Key files                                                                 |
| ----------------------- | ------------------------------------------------------------------------- |
| `src/Schemata.Common/` | `ResourceNameDescriptor.cs`, `ResourceWireNameRules.cs` |
| `src/Schemata.Core/Building/` | `ResourceRegistry.cs`, `DefaultResourceTypeResolver.cs` |
| `src/Schemata.Entity.Repository/Advisors/` | `AdviceAddCanonicalName.cs`, `AdviceAddIdentifier.cs` |
| `src/Schemata.Resource.Foundation/Extensions/` | `ServiceCollectionExtensions.cs` |

## `ICanonicalName`

```csharp
public interface ICanonicalName
{
    string? Name          { get; set; }
    string? CanonicalName { get; set; }
}
```

`Name` holds the leaf ID (`"les-miserables"`), which the application supplies before the repository derives
`CanonicalName`. The latter is the [AIP-122 relative resource name](https://google.aip.dev/122)
(`"publishers/acme/books/les-miserables"`). Both transports suppress `Name` and serialize `CanonicalName` as `name`.
`Uid`, when present, is a separate system identifier; clients address and reference a resource by its canonical name.

## `[CanonicalName]` pattern

```csharp
using Schemata.Abstractions.Entities;

[CanonicalName("publishers/{publisher}/books/{book}")]
public sealed class Book : ICanonicalName
{
    public string? Publisher { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
}
```

`{placeholder}` segments mark variable parts. `ResourceNameDescriptor` resolves each placeholder's CLR property
by position:

- The last placeholder of an `ICanonicalName` type maps to the `Name` property, whatever the placeholder is
  spelled. `books/{bookId}` and `parents/{parent}` both bind the leaf to `Name`.
- Every earlier placeholder maps to a property with the same Pascalized name (`-` and `_` are word separators).

```text
publishers/{publisher}/books/{book}
            {publisher} -> "Publisher" property
            {book}      -> leaf -> "Name" property
```

The pattern on the entity determines public naming independently of the persistence table, display label, and DTO types.
`Singular` Pascalizes the leaf placeholder and `Plural` Pascalizes the collection segment.
`people/{person}` therefore yields `Person` and `People`. A bare placeholder has derived labels but no collection.
A descriptor with no attribute falls back to CLR type-name labels and empty collection paths. Neither case is
addressable at [registration](#registration-invariants).

## `ResourceNameDescriptor`

Descriptors are cached per `RuntimeTypeHandle` in a `ConcurrentDictionary`. Get one with
`ResourceNameDescriptor.ForType<T>()` or `ForType(type)`.

### Properties

| Property             | Description                                                                                                                     |
| -------------------- | ------------------------------------------------------------------------------------------------------------------------------- |
| `Pattern`            | The full pattern, or `null` when no attribute is present                                                                        |
| `Singular`           | Pascalized leaf placeholder, e.g. `"Book"`; falls back to the CLR type name when no attribute is present; otherwise throws `InvalidOperationException` for a non-addressable pattern     |
| `Plural`             | Pascalized collection segment, e.g. `"Books"`; pluralizes the singular when the pattern is a bare placeholder; falls back to the pluralized CLR type name when no attribute is present; otherwise throws alongside `Singular` |
| `Collection`         | The last collection segment, e.g. `"books"`; empty when the type declares no pattern or the pattern is a bare placeholder                                       |
| `CollectionPath`     | Everything up to and including the last collection segment, e.g. `"publishers/{publisher}/books"` — the basis of the HTTP route; empty alongside `Collection` |
| `Package`            | The `[ResourcePackage]` value (route and gRPC service prefix), or `null`                                                        |
| `HasParent`          | `true` when the pattern has parent segments                                                                                     |
| `IsAddressable`      | `true` when the pattern ends in a placeholder preceded by a collection literal                                                  |
| `SupportsReadAcross` | `true` when the entity has `[ReadAcross]` (AIP-159 opt-in)                                                                      |

### Methods

| Method                                          | Description                                                                         |
| ----------------------------------------------- | ----------------------------------------------------------------------------------- |
| `Resolve(entity)`                               | Builds the full canonical name by reading the placeholder properties from an entity |
| `ParseCanonicalName(name)`                      | Splits a relative canonical name into `(ParentValues, LeafName)`; `null` on mismatch |
| `ParentOf(name)`                                | Validates the full name against the pattern and resolves its complete parent; `null` for a root or absent name, `InvalidArgumentException` (`INVALID_NAME`) on mismatch |
| `ParseParent(parent)`                           | Parses a parent path into a placeholder-to-value dictionary                         |
| `BuildParentPredicate<T>(values)`               | Builds a `Where` predicate from parent values, skipping `"-"` (AIP-159)             |
| `ResolveParent(routeValues)`                    | Builds a parent path string from ASP.NET route values; `null` when the pattern declares no parent segments or any parent placeholder is unbound |
| `SetParentFromRouteValues(target, routeValues)` | Sets a DTO's parent-segment properties, and `IChild.Parent` when the route is complete |
| `ClearParentProperties(target)`                 | Nulls every parent channel — parent-segment properties and `IChild.Parent` (used by `UpdateAsync`) |

## Wire-name rules

`ResourceWireNameRules.ResolveWireName(owner, propertyName)` maps a CLR property to its wire field for both
transports:

- `ICanonicalName.Name` is suppressed on the wire.
- `ICanonicalName.CanonicalName` returns `name` (AIP-122).
- `IFreshness.EntityTag` returns `etag` (AIP-154).
- `IEntitiesResult<TEntity, TItem>.Entities` returns the plural collection name of `TEntity` (AIP-140). AIP-132 requires the
  repeated resource field but does not prescribe its plural form.
- Any other property returns its own name; the transport's naming policy (snake_case) applies on top.

`ResolveClrName` inverts these aliases for AIP-161 field-mask parsing, so a mask such as `name,etag` targets the same
properties the response serializes them from.

## AIP-159: reading across collections

`[ReadAcross]` allows `-` in a parent segment. `BuildParentPredicate` leaves that parent ID unbound while
preserving any remaining parent predicates. Without the attribute the same segment produces
`ValidationException` (`CROSS_PARENT_UNSUPPORTED`).

The predicate builder is shared with addressed Get, Update, Delete, and instance custom methods through
`ResourceIdentifiers.Apply`. The attribute is therefore not a read-only switch. On a resource with nonunique
leaf IDs across parents, a wildcard Get can match several rows; the handler uses `SingleOrDefaultAsync`
without a dedicated collision policy. If the API intends to allow wildcards only in List, reject them on
addressed operations in application policy. See [AIP-159](https://google.aip.dev/159) and
[the interaction requirements](aip-interactions.md#method-selection).

## Registration invariants

Resource Foundation checks addressability when preparing a registration. The pattern requires a terminal
placeholder with a collection literal immediately before it. The resource registry also rejects a second entity
claiming the same normalized pattern or the same leaf collection. Pattern comparison ignores literal case and
placeholder labels. Collection names are compared as authored.

For parent binding and the distinction between structural parent segments and canonical reference values, see
[AIP Modeling](aip-modeling.md#identity-parents-and-references).

## Extension points

- `[ResourcePackage("myapi")]` sets the route prefix and gRPC service-name prefix.
- `[ReadAcross]` opts into AIP-159 wildcard-parent support.

## Design rationale

Caching descriptors per `RuntimeTypeHandle` avoids repeated reflection on hot paths. The pattern is declared once
on the entity, so every operation derives names, routes, and parent predicates from a single source.

## Caveats

- For List, HTTP supplies the route parent only when the bound request omits `parent`. The standard
  List handler applies the resulting parent value; a blank parent leaves that filter absent. On gRPC
  the parent comes from the request message. Require a concrete parent in application policy if the
  API does not permit an unscoped List.

- `Singular` and `Plural` throw `InvalidOperationException` on a pattern without a terminal placeholder. Error
  factories use the descriptor's singular only for addressable types and otherwise report the CLR type name.
- `Resolve` throws `ValidationException` (`NotEmpty`) when a placeholder property is null or empty, and
  `MissingFieldException` when the property does not exist on the entity.
- `BuildParentPredicate` throws `MissingFieldException` when a non-wildcard parent value addresses a placeholder
  with no matching property. Skipping it would silently widen the query past the requested parent scope.
- `ParseCanonicalName` returns `null` for a segment-count mismatch, mismatched collection literal, or blank
  placeholder segment. It does not check whether an entity exists.
- Descriptors are keyed by the runtime type and `[CanonicalName]` is not inherited, so a runtime subclass or ORM
  proxy must re-declare the pattern to be addressable.
- Renaming a leaf placeholder or collection segment moves `Singular` / `Plural`, and with them the gRPC service
  and RPC names, the HTTP controller name, or the `ResourceType` in error payloads. Default permission strings
  instead derive from the CLR entity type and operation; see [Security](../security.md).

## See also

- [Resource Overview](overview.md)
- [HTTP Transport](http-transport.md)
- [gRPC Transport](grpc-transport.md)
