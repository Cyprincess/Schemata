# Mapster adapter

`Schemata.Mapping.Mapster` implements `ISimpleMapper` over Mapster. The adapter gives merge calls an existing destination reference even when the engine returns a replacement record.

## Where the code lives

| Item | Path |
| --- | --- |
| Engine setup | `src/Schemata.Mapping.Mapster/SchemataMappingBuilderExtensions.cs` |
| Rule translation | `src/Schemata.Mapping.Mapster/MapsterConfigurator.cs` |
| Mapping entry points | `src/Schemata.Mapping.Mapster/SimpleMapper.cs` |
| Merge, mask and replacement copy | `src/Schemata.Mapping.Foundation/SimpleMapperHelper.cs` |

## Activation

Select `UseMapster()` on `SchemataBuilder` or `SchemataMappingBuilder`. When DI resolves the configuration singleton, the factory clones `TypeAdapterConfig.GlobalSettings`, enables null skipping and reference preservation on the clone, and translates the configured rules. The mapping feature registers the adapter as scoped `ISimpleMapper`, preserving an earlier service registration.

## Mapster configurator

`MapsterConfigurator` groups the configured rules by source and destination type, then opens `NewConfig<TSource, TDestination>()` for each pair. It translates `With` to `MapWith`, `Ignore` to `Ignore` or `IgnoreIf`, and `For`/`From` to `Map`. An empty fluent declaration contributes no rules to group; convention-only mapping is Mapster's own behavior.

## Null handling

Fresh-instance mapping returns the engine's result. Merge and mask calls use the common [mapping semantics](overview.md#merge-semantics). A merge restores matching destination fields when the source member is null or blank. A masked leaf copies the value from a fresh mapped projection, including null when that is the mapped value.

## SimpleMapper

`ISimpleMapper.Map(source, destination)` returns `void`. When Mapster's map-to-target call yields a distinct non-null result, `ReconcileReplacement` copies its writable public properties onto the supplied destination. It leaves the destination reference intact. The merge helper then restores the saved null or blank matching fields. No copy runs when Mapster returns the supplied reference.

For a non-null source and destination, an explicit mask projects to a new instance and copies only selected properties, even when the mask selects every writable property. That path consumes the projected result directly. The reconciliation delegate is present on the mask overload's engine fallback for a null source or destination.

## Caveats

Reconciliation copies only writable properties; it cannot replace the caller's reference or change constructor-only state. Use `Map<TSource, TDestination>(source)` and retain the returned instance when the whole destination needs replacement.

## See also

- [Mapping overview](overview.md)
- [AutoMapper adapter](automapper.md)
- [Multi-engine mapping](../../cookbook/multi-engine-mapping.md)
