# Modules

`Schemata.Modular` selects a module provider and runner for a host. The default provider discovers
module assemblies named by the host build; the default runner invokes their service, middleware
and endpoint hooks.

## Where the code lives

| Concern | Source |
| --- | --- |
| Module contract | `src/Schemata.Abstractions/Modular/IModule.cs`, `ModuleBase.cs`, `ModuleAttribute.cs` |
| Runtime selection | `src/Schemata.Modular/Extensions/SchemataBuilderExtensions.cs`, `ServiceCollectionExtensions.cs`, `ModuleSelection.cs`; `src/Schemata.Modular/Features/SchemataModulesFeature.cs` |
| Discovery and lifecycle | `src/Schemata.Modular/DefaultModulesProvider.cs`, `DefaultModulesRunner.cs`, `ModuleDescriptor.cs`; `src/Schemata.Core/Utilities.cs` |
| Build discovery | `targets/Schemata.Application.Targets/Directory.Build.targets`, `Schemata.Application.Modular.Targets.targets`; `targets/Schemata.Module.Targets/Directory.Build.props`, `Schemata.Module.Targets.props`, `Schemata.Module.Targets.targets`, `Package.Build.props` |

## Module entry point

`IModule` extends `IFeature` and declares no lifecycle methods. `ModuleBase` provides virtual
`Order` and `Priority` properties: `Order` defaults to zero and `Priority` defaults to `Order`.
Override either property independently. The default runner finds public instance hooks named
`ConfigureServices`, `ConfigureApplication` and `ConfigureEndpoints` by reflection. A module
can implement only the hooks it needs. See the [packaging recipe](../cookbook/module-packaging.md#step-2-define-the-module-entry-point)
for an endpoint hook or the [Modular guide](../guides/modular.md#move-the-student-registrations)
for a service registration hook.

## Build-time wiring

- **Module project.** Reference a `Schemata.Module.*.Targets` variant. Its `GetModuleProjectName`
  target returns `$(AssemblyName)` for local project discovery. Its props file also stages
  `Package.Build.props` as `build/$(AssemblyName).props` inside the module's own package.
- **Packaged module.** A direct `PackageReference` imports the packed props file matching the
  package ID. The props contributes `$(MSBuildThisFileName)` to `ModulePackageNames`. Keep the
  assembly name and package ID identical for this convention.
- **Host project.** Reference a modular Application Targets variant. Both
  `Schemata.Application.Modular.Targets` and `Schemata.Application.Complex.Targets` include the
  runtime and pack the discovery target. The base and Persisting variants do not enable it.

`ResolveModuleProjectReferences` runs after `AfterResolveReferences`, queries direct project
references for `GetModuleProjectName`, and combines those names with `ModulePackageNames`.
It writes each name into a `Schemata.Abstractions.Modular.ModuleAttribute` on the host's generated
assembly. A reference supplies build metadata; `UseModular()` activates runtime discovery.

## Runtime sequence

1. `UseModular()` registers the feature using `DefaultModulesRunner` and `DefaultModulesProvider`.
   The feature runs at order and priority 540,000,000. It calls `AddSchemataModules` with the
   selected types and optional runner instance.
2. `AddSchemataModules` checks the host's options for an existing selection before discovery.
   The same types and, if supplied, the same runner instance are idempotent. A different type
   or a different supplied instance is rejected before a second provider can run. The builder
   rejects two different explicit runner instances during configuration.
3. On the first selection, the provider is constructed with the configuration, environment,
   logger and `TimeProvider.System` available as constructor arguments. The routine materializes
   the provider's descriptors into a list and stores it on `SchemataOptions`.
4. The default provider reads `ModuleAttribute` from `Assembly.GetEntryAssembly()`, calls
   `Assembly.Load(name)` per attribute, and selects the first non-abstract `IModule` type in each
   assembly. An assembly without a matching type contributes no descriptor. Descriptors include
   assembly product, description, company, copyright and version when available. Version prefers
   the informational version; its `+` suffix is shortened to eight characters when its length
   is exactly forty, or twelve when longer than twelve.
5. `AddSchemataModules` commits the selection, replaces the `IModulesRunner` binding with the
   selected singleton and invokes its service phase. The default runner constructs module entry
   instances, orders them by `Order`, registers each by concrete type and under `IModule`, and
   invokes each service hook with parameters matched against the service collection,
   configuration and host environment.
6. The feature resolves `IModulesRunner` from the host for the application and endpoint phases.
   The default runner resolves `IModule` instances, orders them by `Priority`, and invokes the
   matching hook. It passes the application builder, and the endpoint builder in the endpoint
   phase; other hook parameters are resolved from the host service provider.

## Extension points

| Contract | Selection and use |
| --- | --- |
| `IModulesProvider` | Supply a different descriptor source with `UseModular<TRunner, TProvider>()`. Combine multiple sources in one provider rather than making multiple conflicting selections. |
| `IModulesRunner` | `UseModular<TRunner>()` selects a custom runner with the default provider. Use `UseModular(runner)` or `UseModular<TRunner, TProvider>(runner)` to supply an instance. The runner, not the provider, is bound in DI by the selection. |
| `IModule` | Implement directly or derive from `ModuleBase`. The runner and provider type parameters appear in opposite order on `SchemataModulesFeature<TProvider, TRunner>` and the `UseModular<TRunner, TProvider>()` extension. |

The builder extensions are in `Microsoft.AspNetCore.Builder`. Use the selection overload to
choose the lifecycle owner, rather than pre-registering `IModulesRunner` in the container.

## Caveats

- Give each discovered assembly a single concrete `IModule` with a public constructor. The
  default provider selects by reflection order and the runner does not define a tie-breaker for
  equal module orders or priorities.
- Keep hooks synchronous and unambiguous. Reflection checks the public method name and does not
  await a returned task. Constructor parameters are matched at startup from the arguments
  supplied by the runner; the default runner constructs module entries with a logger available,
  before the application service provider exists.
- A manual `ModuleAttribute` can name an assembly independently of the reference graph. The
  default provider still needs that assembly to be loadable, and the build does not reconcile
  manual attributes with package or project references.

## See also

- [Modular guide](../guides/modular.md) extracts an existing feature into a module.
- [Module packaging](../cookbook/module-packaging.md) covers a local NuGet package.
- [Feature system](core/feature-system.md) explains host startup phase ordering.
