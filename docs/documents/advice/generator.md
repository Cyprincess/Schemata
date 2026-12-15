# Advice source generator

`Schemata.Advice.Generator` binds advisor interfaces declared in a compilation to generated `RunAsync` extensions. It also generates the runner family in the compilation that owns `AdvicePipeline<TAdvisor>`.

## Where the code lives

| Concern | Source |
| --- | --- |
| Discovery, binding, diagnostic and emission | `generators/Schemata.Advice.Generator/AdvicePipelineGenerator.cs`, `generators/Schemata.Advice.Generator/AdvisorInterfaceInfo.cs` |
| Analyzer target and wiring | `generators/Schemata.Advice.Generator/Schemata.Advice.Generator.csproj`, `Directory.Build.props`, `targets/Directory.Build.targets` |
| Runtime token and contracts | `src/Schemata.Advice/AdvicePipeline.cs`, `src/Schemata.Abstractions/Advisors/IAdvisor.cs` |

## Activation and outputs

The analyzer targets `netstandard2.0`. The repository adds it to `src/` projects in `Directory.Build.props`; Schemata target packages pack it as an analyzer. A project using a generated extension for an existing public interface can reference the assembly containing that extension. A project declaring a new advisor interface needs the analyzer active when that project compiles.

| Compilation when the analyzer runs | Output |
| --- | --- |
| Declares `Schemata.Advice.AdvicePipeline<TAdvisor>` | `AdviceRunner.Arity1.g.cs` through `AdviceRunner.Arity16.g.cs`, plus extensions for eligible interfaces declared in that compilation. |
| References `Schemata.Advice.AdvicePipeline<TAdvisor>` | Extensions for eligible interfaces declared in that compilation; the runner types come from the reference. |
| Has only the Abstractions reference | Neither family. |

## Interface matching

The syntax pass selects interface declarations with a base list. The semantic pass looks for a constructed `IAdvisor<T1, …, TN>` whose generic definition directly implements the `Schemata.Abstractions.Advisors.IAdvisor` marker. Aliases and inherited contracts participate; unrelated types with the same simple name do not. If several contracts match, the generator takes the first matching direct base or, failing that, the first matching inherited interface. It emits one overload for the selected signature.

The extension is emitted in `Schemata.Advice`. It takes `AdvicePipeline<TAdvisor>`, `AdviceContext`, the advisor's domain arguments in order, and an optional `CancellationToken`. Repository update, add, and remove advisors pass `MutationOptions` before cancellation. The generator includes type parameters and constraints from the interface and its enclosing types, disambiguates repeated parameter names, and qualifies argument types. It deduplicates partial declarations and encodes namespaces, containing types, and generic arities into hint identities so equal simple names in different scopes do not collide.

## Extension points

Declare one public or internal interface that inherits a supported advisor contract, import `Schemata.Advice` at the call site, and call `Advisor.For<TAdvisor>().RunAsync(...)`. The generator binds the call; DI registration supplies the implementations at runtime. See the [runtime reference](runtime.md) for how the runner consumes them.

## Caveats

- `SKA001` is an error on an advisor declaration inaccessible to the generated top-level class. Internal or protected-internal declarations cap the generated extension at internal; private, protected and private-protected declarations do not receive it. The containing types also affect accessibility.
- The generated runner family covers 1 through 16 domain arguments. Group additional arguments into a typed stage context.
- `SchemataSkipGenerators=true` disables the repository's `src/` analyzer project reference. `docs/docfx.json` sets it for metadata generation, so consult this reference or generated source for these members rather than relying on the DocFX signatures.

## See also

- [Advice overview](overview.md)
- [Advice runtime](runtime.md)
- [Advice pipeline](../core/advice-pipeline.md)
