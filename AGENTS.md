# Repository guidelines

Schemata is a modular ASP.NET Core application framework. Write published documentation, code, tests, configuration, commit messages and agent instructions in English. Treat the current checkout as authoritative; inspect uncommitted edits before changing a file and preserve concurrent work.

## Find the owner

| Task | Start here |
| --- | --- |
| Package selection and inventory | [Packages](docs/documents/packages.md), `targets/` and the project files under `src/` and `generators/` |
| Host startup | [Feature system](docs/documents/core/feature-system.md), `src/Schemata.Core/Extensions/WebApplicationBuilderExtensions.cs`, `SchemataBuilder.Invoke`, `SchemataStartup.Configure` |
| Generated advice | [Generator](docs/documents/advice/generator.md), [runtime](docs/documents/advice/runtime.md), `generators/Schemata.Advice.Generator/` |
| Request and stream scopes | [Dispatch](docs/documents/dispatch/overview.md), [streams](docs/documents/dispatch/streams.md), `src/Schemata.Dispatch/Runtime/` |
| Persistence and commit outcomes | [Mutation pipeline](docs/documents/repository/mutation-pipeline.md), [unit of work](docs/documents/repository/unit-of-work.md), `src/Schemata.Entity.Repository/` and the selected provider |
| Security and tenant boundaries | [Security](docs/documents/security.md), [tenancy](docs/documents/tenancy.md), `src/Schemata.Core/Building/ResourceBuilderSecurityExtensions.cs` and the domain registration |
| HTTP, gRPC and reflection | [Transport surfaces](docs/documents/transport-surfaces.md), the domain adapter and `src/Schemata.Transport.Grpc/MappedGrpcServiceDescriptorContributor.cs` |
| Identity, OAuth and provisioning | [Identity](docs/documents/identity.md), [Authorization](docs/documents/authorization.md), [SCIM](docs/documents/scim.md) |
| Workflow, jobs and other domains | [Component index](docs/documents/overview.md) |
| SKM | [Modeling](docs/modeling/overview.md), `generators/Schemata.Modeling.Generator/` |

## Implementation rules

- Use explicit imports, nullable annotations and the language and analyzer settings in `Directory.Build.props`. `ConfigureAwait.Fody` is wired into `src/`; omit manual `ConfigureAwait(false)` there.
- In `src/`, narrow nullable values with pattern matching and early returns. Avoid `value!.Member` and `value![i]`. Reserve `null!` and `default!` for runtime-satisfied contracts or definite-assignment sentinels, with the reason at the declaration. Tests are exempt.
- Keep versions in `Directory.Packages.props`, including framework-specific groups. Do not put `Version` on `PackageReference`. Product versions live in `eng/Versions.props`. Preserve signing and localization settings. Do not edit upstream-generated `eng/common/**`.
- Keep service registration (`Order`, including finalizers) separate from middleware and endpoint configuration (`Priority`). Use enumerable DI for advisor chains and `TryAddEnumerable` for repeatable service/implementation pairs. Preserve keyed overrides.
- Trace `AdviceContext` from the pipeline root. Check the keyed validation stage even for a plain request. Verify the domain's actual authentication and authorization registrations independently of service availability.
- Place persistence invariants in repository advisors, request policy in the relevant dispatch or handler stage, a business action in one handler, durable processes in Flow and deferred work in Scheduling. Check ownership of commit, rollback and post-commit failure before changing retries.
- Keep entity, write request, detail and summary roles explicit. Prefer a standard method when its semantics fit. Use a custom method for a named transition or side effect. Inspect actual mapped endpoints and marshallers; do not infer a gRPC client proxy from a server interface.

## Documentation and standards

- Start with [resource design](docs/guides/aip-resource-design.md). Keep requirements in [modeling](docs/documents/resource/aip-modeling.md), [interactions](docs/documents/resource/aip-interactions.md) or [business logic](docs/documents/resource/aip-business-logic.md). The [business action recipe](docs/cookbook/resource-business-action.md) owns the worked example.
- Use “API Improvement Proposals (AIPs)” or the specific `AIP-<number>` in prose. Read the exact primary text for every standard cited, including `https://google.aip.dev/<number>`. Classify each applicable requirement separately for HTTP and gRPC: `Enforced`, `Extension point`, `Application responsibility`, `Partial`, `Not implemented` or `Not applicable`. Explain conditions and gaps. Trace binding, policy, mapping, storage, result envelope and final wire representation; a CLR shape alone proves neither compliance nor a gap.
- Keep the root README useful on its own: a short opening, project overview, package choices, examples and scope. Package READMEs also appear on NuGet. Check `_ReadmeFile` in `Directory.Build.props`, use absolute links and repeat enough context for readers outside the repository.
- Use `docs/guides/` for first use, `docs/cookbook/` for self-contained scenarios, `docs/documents/` for reference and `docs/modeling/` for SKM. Maintain one authoritative page per topic. Update its overview, TOC and inbound links. Run or trace examples and disclose which. Keep `docs/superpowers/` and `docs/issues/` private and uncommitted.
- Match the structure of sibling pages. Guides walk through one outcome and end with verification and next steps. Recipes state the goal and prerequisites, use numbered `Step N:` headings and cover common pitfalls. References open with behavior and source locations, then describe the contract and its limits. Close topic pages with `See also`; keep indexes navigational.
- Follow Conventional Commits and `cog.toml`. Leave the generated section of `docs/CHANGELOG.md` to the changelog generator.

## Development and verification

`global.json` selects SDK `11.0.101`, Arcade and the ASP.NET Core `10.0.16` runtime. `Directory.Build.props` targets `net10.0;net11.0` for source, target and test projects. Both generators target `netstandard2.0`. Initialize `specs/cel` and `specs/bpmn` with `git submodule update --init --recursive` for conformance work.

Use focused Release builds and tests. The full solution is `Schemata.slnx`. For the Arcade build matrix, Linux time-zone setup, Windows BPMN run and trusted publishing conditions, read `.github/workflows/build.yml`. The documentation workflow is `.github/workflows/docs.yml`.

```shell
dotnet build src/Schemata.Core/Schemata.Core.csproj -c Release
dotnet test tests/Schemata.Dispatch.Integration.Tests -c Release --filter "FullyQualifiedName~RequestDispatcherShould"
docfx metadata docs/docfx.json && docfx build docs/docfx.json
```

- Use xUnit `Assert`, Moq where needed, `<Subject>Should` classes and `Pascal_Snake_Case` test methods. Integration projects own their hosts; use local SQLite for persistence. Keep tests independent of live brokers and containers.
- `Directory.Build.targets` configures Arcade's VSTest coverage collection. Check the actual run and target framework before reporting a result.
- Check `tests/Schemata.Flow.Bpmn.Conformance.Tests/PendingCatalog.cs` and `tests/Schemata.Expressions.Cel.Integration.Tests/Conformance/cel-spec-skips.txt` before making coverage claims. Keep the BPMN stale-entry guard active.
