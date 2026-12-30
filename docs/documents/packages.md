# Packages

Choose one target package per project. **Application** hosts the ASP.NET Core pipeline. **Business** supplies contracts to a class library. **Module** supplies contracts and build assets for a library loaded by a modular host. The variant determines what the package brings into the project. The host still selects features, providers and endpoints at startup.

## Where the code lives

`Directory.Build.props` sets the target frameworks. Each family under `targets/` has a `Directory.Build.props` for base items and a `Directory.Build.targets` for project switches. `targets/Directory.Build.targets` packs the framework markers and advice generator for every variant and evaluates the shared repository and SKM switches.

## Application targets

| Package | Direct contents beyond the advice generator |
| --- | --- |
| `Schemata.Application.Targets` | `Schemata.Core` and the `Microsoft.AspNetCore.App` framework reference |
| `Schemata.Application.Persisting.Targets` | Base contents plus `Schemata.Entity.Repository` |
| `Schemata.Application.Modular.Targets` | Base contents plus `Schemata.Modular` and the host build target for module discovery |
| `Schemata.Application.Complex.Targets` | Both Persisting and Modular contents, SKM, Tenancy, Authorization, Identity, Security, Mapster, Resource HTTP and gRPC, and FluentValidation |

For the exact packages behind each capability, see the [composition switches](#msbuild-flag-reference). Select a database provider separately. The [Student API](../guides/getting-started.md) shows how to assemble a host.

## Business targets

| Package | Direct contents beyond the advice generator |
| --- | --- |
| `Schemata.Business.Targets` | `Schemata.Abstractions` |
| `Schemata.Business.Persisting.Targets` | Base contents plus `Schemata.Entity.Repository` |
| `Schemata.Business.Complex.Targets` | Persisting contents plus SKM and the Authorization, Identity, Mapping and Security skeletons |

## Module targets

| Package | Direct contents beyond the advice generator |
| --- | --- |
| `Schemata.Module.Targets` | `Schemata.Abstractions`, `Microsoft.AspNetCore.App` and module build assets |
| `Schemata.Module.Persisting.Targets` | Base contents plus `Schemata.Entity.Repository` |
| `Schemata.Module.Complex.Targets` | Persisting contents plus SKM, the Authorization, Identity, Mapping and Security skeletons, and FluentValidation |

The module build exports its assembly name through `GetModuleProjectName` for project references and `Package.Build.props` for packaged modules. The host's `Schemata.Application.Modular.Targets.targets` collects these names and emits `ModuleAttribute` entries. See [module packaging](../cookbook/module-packaging.md) and [runtime discovery](modules.md).

## MSBuild flag reference

The ten target projects under `targets/Schemata.{Application,Business,Module}.Targets/` set these properties **when building the packages**. Setting one in a consuming application does not change an installed package. The tables above describe the shipped variants; a switch in this table need not be enabled by any variant.

| Property | Application | Business | Module |
| --- | --- | --- | --- |
| `UseRepository` | `Schemata.Entity.Repository` | Same | Same |
| `UseDSLTargets` | `Schemata.Modeling.Generator.dll` and `Parlot.dll` as analyzers | Same | Same |
| `UseModularTargets` | `Schemata.Modular` and host build target | N/A | N/A |
| `UseTenancy` | `Schemata.Tenancy.Foundation` | N/A | N/A |
| `UseTenantActor` | `Schemata.Tenancy.Actor` | N/A | N/A |
| `UseAuthorization` | `Schemata.Authorization.Foundation` | `Schemata.Authorization.Skeleton` | Same as Business |
| `UseIdentity` | `Schemata.Identity.Foundation` | `Schemata.Identity.Skeleton` | Same as Business |
| `UseSecurity` | `Schemata.Security.Foundation` | `Schemata.Security.Skeleton` | Same as Business |
| `UseMapping` | N/A | `Schemata.Mapping.Skeleton` | Same as Business |
| `UseMapster` | `Schemata.Mapping.Mapster` | N/A | N/A |
| `UseValidation` | `Schemata.Validation.FluentValidation` | N/A | Same as Application |
| `UseResource` | N/A | `Schemata.Resource.Skeleton` | Same as Business |
| `UseResourceHttp` | `Schemata.Resource.Foundation` and `Schemata.Resource.Http` | N/A | N/A |
| `UseResourceGrpc` | `Schemata.Resource.Foundation` and `Schemata.Resource.Grpc` | N/A | N/A |
| `UseFlow` | `Schemata.Flow.Foundation` | `Schemata.Flow.Skeleton` | Same as Business |
| `UseInsight` | `Schemata.Insight.Foundation` | `Schemata.Insight.Skeleton` | Same as Business |
| `UsePush` | `Schemata.Push.Foundation` | `Schemata.Push.Skeleton` | Same as Business |
| `UseReport` | `Schemata.Report.Foundation` | `Schemata.Report.Skeleton` | Same as Business |

## Package layers

Component packages live under `src/`, composition targets under `targets/`, and the two source
generators under `generators/`. A package reference makes its API available to the project; use the
owning component's registration to enable a feature and map its endpoints separately when needed.

In the inventory below, prepend `Schemata.` to each family and append the suffix after a dot. For instance, `Push` with `WebPush` is `Schemata.Push.WebPush`. Skeleton packages expose contracts; Foundation packages provide implementations and registration. Other suffixes identify providers, transports or bridges. The inventory describes available projects, not the dependency closure of a target.

| Family | Suffixes |
| --- | --- |
| Standalone packages | `Abstractions`, `Advice`, `Common`, `Core`, `Dispatch`, `Modular`, `Scim` (use `Schemata.` plus the package name) |
| Actor | Skeleton, Foundation, Event, Scheduling |
| Authorization | Skeleton, Foundation, Identity, Scim |
| Caching | Skeleton, Memory, Redis |
| Dispatch | RabbitMq |
| Domain | Skeleton |
| Entity | Repository, Cache, EntityFrameworkCore, Event, LinqToDB |
| Event | Skeleton, Foundation (optional repository-backed subscriptions), RabbitMq |
| Expressions | Skeleton, Aip, Cel, Order |
| Flow | Skeleton, Foundation, Actor, Bpmn, Event, Grpc, Http, Scheduling, StateMachine |
| Identity | Skeleton, Foundation, Scim |
| Insight | Skeleton, Foundation, Grpc, Http |
| Mapping | Skeleton, Foundation, AutoMapper, Mapster |
| Push | Skeleton, Foundation, Actor, CloudEvents, CloudEvents.Nats, Grpc, Http, StandardWebhooks, WebPush |
| Quota | Skeleton, Foundation, Grpc, Http |
| Report | Skeleton, Foundation, Actor, Grpc, Http |
| Resource | Skeleton, Foundation, Grpc, Http |
| Scheduling | Skeleton, Foundation, Event, Grpc, Http |
| Security | Skeleton, Foundation |
| Tenancy | Skeleton, Foundation, Actor, Caching, Dispatch |
| Transport | Grpc, Http, RabbitMq |
| Validation | Skeleton, FluentValidation |

## Optional runtimes not in any meta-target

Add direct references for the capabilities the host uses. Select the runtime first, then add the adapters it needs:

- [Dispatch](dispatch/overview.md): install `Schemata.Dispatch` for in-process unary requests and scoped streams; add `Schemata.Dispatch.RabbitMq`, `Schemata.Transport.RabbitMq` and ASP.NET Core Data Protection when unary requests cross hosts over RabbitMQ.
- [Flow](flow/overview.md) and [Scheduling](scheduling/overview.md): select an engine and add the scheduling bridge for timer catches.
- [Insight](insight/overview.md) and [Report](report/overview.md): select query sources and snapshot storage.
- [Push](push/overview.md): install `Schemata.Push.Foundation` and configure providers in the host. Enroll subscriptions through Push; submit business notifications to an audience. Add `Schemata.Scheduling.Foundation` for deferred delivery or map a [control-plane adapter](push/control-plane.md).
- [Quota](quota/overview.md): select the accounting runtime and the [transports](quota/transports.md) for client operations.
- [SCIM](scim.md): choose the Identity or Authorization adapter for the resources the host provisions.
- [Tenancy](tenancy.md): select the actor, cache and dispatch adapters independently of the base tenancy feature.

## See also

- [Transport surfaces](transport-surfaces.md) lists endpoint registrations by domain.
- [Built-in features](core/built-in-features.md) lists dependencies and startup order.
