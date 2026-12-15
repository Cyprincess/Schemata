# AutoMapper adapter

`Schemata.Mapping.AutoMapper` implements `ISimpleMapper` over AutoMapper. It translates the application's configured field rules into a singleton `MapperConfiguration`.

## Where the code lives

| Item | Path |
| --- | --- |
| Engine setup | `src/Schemata.Mapping.AutoMapper/SchemataMappingBuilderExtensions.cs` |
| Rule translation | `src/Schemata.Mapping.AutoMapper/AutoMapperConfigurator.cs` |
| Mapping entry points | `src/Schemata.Mapping.AutoMapper/SimpleMapper.cs` |
| Rule validation | `src/Schemata.Mapping.Skeleton/Configurations/Map.cs` |

## Activation

Call `UseAutoMapper()` on `SchemataBuilder` or `SchemataMappingBuilder`. The singleton factory reads `IOptions<SchemataMappingOptions>` and the registered `ILoggerFactory`. The mapping feature registers the adapter as scoped `ISimpleMapper`, preserving an earlier service registration.

## AutoMapper configurator

The configurator groups actual rules by source and destination type and calls `CreateMap<TSource, TDestination>()` for each group. It configures a non-null source member condition and `PreserveReferences()` for these maps. `For`/`From` uses `ForMember` and `MapFrom`; `Ignore` uses `Ignore` or a negated `Condition`; `With` supplies a whole-object `ConvertUsing` rule.

An empty Schemata `.Map<TSource, TDestination>()` call contributes no pair. Supply at least one field rule or converter for each pair this adapter must register. A configured field missing a source expression, converter or ignore fails when the mapping options are built. This check is distinct from AutoMapper's own configuration validation.

## Null handling

Projection returns the engine's mapped object, with values determined by its rules and destination defaults. The foundation helper wraps merge calls, preserving a matching destination field when the source value is null or whitespace. An explicit mask uses a fresh projection and copies selected paths, including a null leaf value if the projection contains null.

## Caveats

The adapter invokes map-to-target on merge calls and does not reconcile replacement results. If an engine-specific converter constructs a replacement that the caller needs, use the projection overload and retain its return value.

## See also

- [Mapping overview](overview.md)
- [Mapster adapter](mapster.md)
- [Multi-engine mapping](../../cookbook/multi-engine-mapping.md)
