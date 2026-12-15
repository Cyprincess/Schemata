# Core overview

`Schemata.Core` assembles application features and connects them to ASP.NET Core startup. The
builder stages service registrations and option callbacks, then the startup filter runs the
application and endpoint phases against the resulting host.

## Where the code lives

| Concern | Source |
| --- | --- |
| Host entry point | `src/Schemata.Core/Extensions/WebApplicationBuilderExtensions.cs`, `Extensions/ServiceCollectionExtensions.cs` |
| Staging and service composition | `src/Schemata.Core/SchemataBuilder.cs`, `SchemataOptions.cs`, `Configurators.cs`, `Services.cs` |
| Middleware and endpoints | `src/Schemata.Core/SchemataStartup.cs`, `Extensions/ApplicationBuilderExtensions.cs`, `Extensions/EndpointBuilderExtensions.cs` |
| Feature contract | `src/Schemata.Core/Features/ISimpleFeature.cs`, `FeatureBase.cs`, `IFeatureFinalizer.cs`; `src/Schemata.Abstractions/IFeature.cs` |

## Startup sequence

`WebApplicationBuilder.UseSchemata(schema, configure)` delegates to `AddSchemata` with the host
service collection, configuration and environment. `AddSchemata` creates a staging builder,
uses `TryAdd` registrations for the startup filter, the options singleton and
`TimeProvider.System`, invokes the schema callback and then the optional options callback.
`SchemataBuilder.Invoke` flushes staged services, runs service hooks and finalizers, and applies
remaining configurators. `AddSchemata` also makes the resource registry available to the host.

`SchemataStartup` invokes application hooks by `Priority`. When the host has an
`EndpointDataSource`, the filter also invokes endpoint hooks through `UseEndpoints`. The
filter then removes the `Features` entry from the shared options and calls the next startup
filter or application configuration. See [Feature system](feature-system.md#lifecycle) for
ordering and for the snapshots taken by each phase.

## The three buckets

| Bucket | What it holds and when it is applied |
| --- | --- |
| `Services` | A staging `IServiceCollection`. Direct additions and `ConfigureServices(...)` entries are copied to the host in insertion order before feature service hooks. The staging collection is then cleared. |
| `Configurators` | Deferred delegates keyed by the configured type or type pair. Feature hooks can consume them. Remaining single-parameter options are registered with the host's options system. |
| `Options` | The shared named options store, the build-time logger factory and the startup feature dictionary. The store remains registered after startup discards the feature dictionary. |

A `Use*` method can register a feature, stage a callback, add descriptors or record options. A
feature's service hook receives the host collection, not `builder.Services`, so it can act on
registrations already flushed or added by other service hooks.

## Package structure

Core references `Schemata.Abstractions` and `Schemata.Common` plus the Security and Expressions
skeleton packages. The independent `Schemata.Advice` runtime combines the abstraction contracts
with the generated advisor runners. Start with [Packages](../packages.md) to select a host
package, then opt into the required features.

## Extension points

- Extend `FeatureBase` and register it with `AddFeature<T>()` to participate in startup.
- Use `ConfigureServices(...)` for service registration without a feature lifecycle.
- Call `ReplaceLoggerFactory(...)` to change the factory used for build-time feature diagnostics.

## See also

- [Feature system](feature-system.md) covers lifecycle, dependencies and deferred options.
- [Built-in features](built-in-features.md) lists activation methods and priority values.
- [Advice pipeline](advice-pipeline.md) describes runtime operation hooks rather than host startup.
