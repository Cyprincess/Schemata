# Mapping

`ISimpleMapper` projects an object into a new result or updates a supplied destination. Select one adapter, AutoMapper or Mapster, at startup. Shared helpers define merge and field selection; engine rules define how a source is projected to a destination type.

## Where the code lives

| Item | Path |
| --- | --- |
| Mapping contract | `src/Schemata.Mapping.Skeleton/ISimpleMapper.cs` |
| Mask parsing | `src/Schemata.Mapping.Skeleton/MaskTree.cs` |
| Mapping declarations | `src/Schemata.Mapping.Skeleton/SchemataMappingOptions.cs`, `src/Schemata.Mapping.Skeleton/Configurations/Map.cs` |
| Merge and selected copy | `src/Schemata.Mapping.Foundation/SimpleMapperHelper.cs` |
| Scoped registration | `src/Schemata.Mapping.Foundation/Features/SchemataMappingFeature.cs` |
| Resource update boundary | `src/Schemata.Resource.Foundation/ResourceOperationHandler.Update.cs` |

## Startup

`UseMapping()` creates a builder. `UseAutoMapper()` or `UseMapster()` adds the engine configuration singleton and a mapping feature. The feature registers `ISimpleMapper` with `TryAddScoped`, so select one engine in the application.

## ISimpleMapper

| Overload | Result |
| --- | --- |
| `Map<TSource, TDestination>(source)` | Returns a new mapped result using engine rules and destination defaults, or a null result from the engine. |
| `Map(source, destination)` | Maps onto an existing object and preserves matching null or blank source members. |
| `Map(source, destination, fields)` | Copies selected properties from a staged projection onto an existing object. |

`MapperExtensions.Each` and `EachAsync` apply projection to each element of a sequence and drop null results. When an application needs a whole replacement object, retain the projection return value. The two destination-taking overloads return `void`.

## Merge semantics

`SimpleMapperHelper.MapMerging` snapshots writable destination properties whose same-named readable source property is null or whitespace-only. It invokes the engine, then restores the saved values. Zero and `false` count as populated values. A differently named source in a custom field rule does not participate in the helper's same-name snapshot.

## Field-mask semantics

`SimpleMapperHelper.MapWithMask` parses CLR property paths against the destination type. An empty tree does not map or copy. Otherwise, the helper projects one fresh destination and copies from it to the real destination, even when every writable property is selected. A null projection fails. A null source or destination goes directly to the adapter's map-to-target delegate instead.

A selected leaf replaces the whole member with the projected value, including null, an object, a collection or a record. A descendant selection preserves unselected siblings. When the projected subtree exists but its target is null, the helper creates a destination subtree and copies only the selected descendants; the type must be constructible through `Activator.CreateInstance`. Invalid or collection-traversing paths throw `ArgumentException`.

The resource handler uses a merge for an omitted mask, selects every writable entity property for `*`, and resolves other values to CLR paths relative to the entity. After mapping it restores framework-managed fields. An explicit empty mask changes no mapped members, but the update can still stage a write and refresh server fields. See the [HTTP and gRPC requirement matrix](../resource/aip-interactions.md#create-update-and-delete) for the transport contract and the limits against [AIP-134](https://google.aip.dev/134) and [AIP-161](https://google.aip.dev/161).

## Declaring mappings

The mapping builder and the service collection's `Map<,>` extension queue `SchemataMappingOptions` configuration. A declaration contributes its actual rules: an empty declaration does not register a type pair. Use at least one rule per pair when the adapter needs an explicit type map.

| Method | Effect |
| --- | --- |
| `For(destination)` then `From(source)` | Select a property and supply its source expression. |
| `For(destination)` then `Ignore()` | Skip the destination property. |
| `For(destination)` then `Ignore((s, d) => ...)` | Skip when the predicate holds. |
| `With(source => destination)` | Register a whole-object converter. |

A field rule needs a source expression or ignore. Configuration throws `InvalidOperationException` when it builds the options for an incomplete field rule.

## Extension points

Use fluent rules for portable field mappings. Engine-specific rules belong in the engine configuration, and a different engine can implement `ISimpleMapper` directly. Build AutoMapper-specific rules before the configuration is constructed; resolving its singleton does not make the existing rules mutable.

## See also

- [AutoMapper adapter](automapper.md)
- [Mapster adapter](mapster.md)
- [Object mapping guide](../../guides/object-mapping.md)
