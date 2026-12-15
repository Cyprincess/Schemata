# Feature system

A feature contributes services, middleware or endpoint mappings to a Schemata host. Service
hooks sort by `Order`; application and endpoint hooks sort independently by `Priority`.
Registration also processes dependency metadata before it stores the feature.

## Where the code lives

| Concern | Source |
| --- | --- |
| Hooks and ordering | `src/Schemata.Abstractions/IFeature.cs`, `SchemataConstants.cs`; `src/Schemata.Core/Features/ISimpleFeature.cs`, `FeatureBase.cs`, `IFeatureFinalizer.cs` |
| Service composition | `src/Schemata.Core/SchemataBuilder.cs`, `Configurators.cs`, `SchemataOptions.cs` |
| Dependencies | `src/Schemata.Core/Extensions/SchemataOptionsExtensions.cs`, `Features/DependsOnAttribute.cs`, ``Features/DependsOnAttribute`1.cs``, `Features/InformationAttribute.cs`; `src/Schemata.Common/AppDomainTypeCache.cs` |
| Runtime hooks | `src/Schemata.Core/SchemataStartup.cs`, `Extensions/ApplicationBuilderExtensions.cs`, `Extensions/EndpointBuilderExtensions.cs` |

## Order vs priority

`ISimpleFeature` extends `IFeature` and declares `ConfigureServices`, `ConfigureApplication` and
`ConfigureEndpoints`. `FeatureBase` supplies empty virtual hooks, `Priority` of `int.MaxValue`,
and `Order` equal to `Priority`. Override either value to place a feature in the applicable
sequence. The three feature sorts are ascending and stable over the registry's iteration order;
a tie keeps registration order. The [feature table](built-in-features.md) lists built-in values.
Dependencies affect registry insertion; they do not override the numeric phase orders.

## Lifecycle

1. **`ConfigureServices`.** `SchemataBuilder.Invoke` copies staged descriptors to the host
   before taking a feature snapshot sorted by `Order`. Each feature's hook gets the real host
   service collection, shared options, configurators, application configuration and environment.
2. **`FinalizeServices`.** The builder takes a fresh snapshot and runs `IFeatureFinalizer`
   implementations in `Order` sequence. This is the phase for materializing declarations that
   features collected during service setup. Resource uses it to emit registrations from the
   shared registry. The builder then applies remaining configurators.
3. **`ConfigureApplication`.** `SchemataStartup` runs a fresh `Priority`-ordered snapshot and
   passes the application builder, configuration and environment to each feature.
4. **`ConfigureEndpoints`.** When an `EndpointDataSource` is registered, the startup filter calls
   the endpoint hooks inside `UseEndpoints`, using a fresh `Priority`-ordered snapshot. The
   filter then removes the feature map from the options store.

A feature added during a service hook misses the original service snapshot. It can still
participate in the finalizer and later phases because those read the registry separately.

## Configurators

`Configure<T>(action)` places a callback in `Configurators` under the options type. Repeated
calls compose in registration order. `Pop<T>()` returns and removes the callback (and throws if
absent); `PopOrDefault<T>()` supplies an empty callback when absent. Remaining single-parameter
callbacks become `IConfigureOptions<T>` instances for the default options name.

The two-parameter overload keys the callback by the `(T1, T2)` type pair. Its owning feature
must consume it; the builder throws for a two-parameter entry left at the end of service
composition.

## DependsOn and Information

| Attribute | Effect at feature registration |
| --- | --- |
| `[DependsOn<TFeature>]` | Recursively registers a missing dependency before inserting the feature. `UseControllers()` brings in Routing through this form. |
| `[DependsOn(typeof(SomeFeature))]` | Checks the current registry and logs if the dependency is missing; does not add it. This form accepts an open generic type definition. |
| `[DependsOn("Fully.Qualified.Name")]` | Resolves the type through `AppDomainTypeCache` and checks the current registry; does not add a feature. |
| `[Information("message", args...)]` | Logs a message at the specified level if the Logging feature is already registered. |

For check-only dependencies, a missing required dependency logs an error; `Optional = true`
logs at information level instead. The check runs at registration time, so staging a dependency
later does not prevent the earlier diagnostic. The check itself does not stop registration.

`AddFeature` uses the feature type's `RuntimeTypeHandle` for registry identity. Repeated
registration keeps one feature per closed type, while two different closed types register
separately. `HasFeature(typeof(SchemataSessionFeature<>))` also matches a registered closed
instantiation.

### Metadata publication

`AppDomainTypeCache` publishes immutable snapshots of indexed assemblies, names and exported
types. Initial discovery is serialized for independent readers. During a refresh, a concurrent
or reentrant reader can use the last snapshot rather than block on discovery. The index retries
assemblies whose exported types could not be loaded because a dependency was missing or type
loading was incomplete, and refreshes after new non-dynamic assemblies load.

## Extension points

- Override `FeatureBase` service, application or endpoint hooks to place application work in
  the appropriate phase, and implement `IFeatureFinalizer` when the work needs declarations
  collected from other service hooks.
- Keep related `Use*` extensions in `Microsoft.AspNetCore.Builder` so they are available
  alongside the framework's host configuration methods.
- Use `SchemataOptions.Set<T>`, `Get<T>` and `Pop<T>` to record, read or consume named setup data.
  Setting a value to `null` removes its entry.

## Caveats

- The feature map deduplicates feature instances, not application callbacks. A `Use*` call can
  stage a callback on every invocation even when its feature is already registered.
- MVC automatic discovery removes assembly parts marked with `SchemataExtensionAssemblyAttribute`.
  Register `SchemataExtensionPart<T>` for a selected controller from one of those assemblies.

## See also

- [Core overview](overview.md) traces host startup and staging.
- [Built-in features](built-in-features.md) lists activation and priority.
- [Modules](../modules.md) describes independent ordering of module hooks within the module feature.
