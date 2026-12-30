# Schemata

Schemata turns your .NET business logic into HTTP and gRPC APIs.

[![Build](https://img.shields.io/github/actions/workflow/status/Cyprincess/Schemata/build.yml)](https://github.com/Cyprincess/Schemata/actions/workflows/build.yml)
[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=Schemata&metric=alert_status)](https://sonarcloud.io/summary/new_code?id=Schemata)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=Schemata&metric=coverage)](https://sonarcloud.io/summary/new_code?id=Schemata)
[![License](https://img.shields.io/github/license/Cyprincess/Schemata.svg)](https://github.com/Cyprincess/Schemata/blob/master/LICENSE)
![net10.0](https://img.shields.io/badge/Net-10.0-brightgreen.svg)
![net11.0](https://img.shields.io/badge/Net-11.0-brightgreen.svg)

Schemata is a modular framework for business applications built on ASP.NET Core. It connects the work an application does inside a request with the work that continues after the request ends: saving changes, publishing events, running jobs and resuming business processes.

Consider an order service. The public API accepts an order and returns a summary. An operator can approve it, a warehouse can report shipment, and a timer can expire an unpaid order. These operations have different lifetimes and permissions. Schemata lets the application keep the approval rule in one handler, the storage rules in the repository, and the sequence of events and deadlines in a process definition.

## How an application fits together

- **A host selects features.** `UseSchemata` connects the framework to ASP.NET Core. The application picks its database, mapping engine, transports and security policies. A feature contributes services, middleware or endpoints during startup.
- **A resource describes a public contract.** A stored entity, a write request, a detail view and a list summary can be separate types. A customer can see an order total without receiving internal settlement fields. Standard operations and named business actions can share the same resource identity.
- **A handler owns an operation.** Commands change state; queries read it. HTTP and gRPC adapters can dispatch to the same handler. The handler can also run in process without constructing an HTTP request.
- **Advisors apply policy.** Ordered advisors can inspect a request, reject it before the handler runs, or act on its result. Repository advisors apply rules at the data boundary, including when the caller is a job rather than an endpoint.
- **A module packages a domain.** A library can contribute startup hooks to a modular host. A business library can instead share models and operations without owning any part of startup.

## A query in a small host

This example calculates a shipping fee in cents. The endpoint binds the order subtotal and delegates the pricing decision to a query handler. It uses the in-process dispatcher and needs neither a database nor a broker.

In an empty directory with a .NET 10 or .NET 11 SDK:

```shell
dotnet new web
dotnet add package --prerelease Schemata.Application.Targets
dotnet add package --prerelease Schemata.Dispatch
```

Replace `Program.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;

var builder = WebApplication.CreateBuilder(args);
builder.UseSchemata(schema => schema.UseRouting());
builder.Services.AddDispatch();
builder.Services.AddScoped<IRequestHandler<ShippingQuote, int>, ShippingQuoteHandler>();

var app = builder.Build();
app.MapGet("/shipping/{subtotalCents:int:min(0)}",
    (int subtotalCents, IRequestDispatcher dispatcher, CancellationToken ct) =>
        dispatcher.SendAsync<ShippingQuote, int>(new ShippingQuote(subtotalCents), ct));
app.Run();

public sealed record ShippingQuote(int SubtotalCents) : IQuery<int>;

public sealed class ShippingQuoteHandler : IRequestHandler<ShippingQuote, int>
{
    public Task<int> HandleAsync(ShippingQuote request, AdviceContext context, CancellationToken ct)
    {
        const int freeShippingThreshold = 5_000;
        const int standardFee = 495;
        return Task.FromResult(request.SubtotalCents >= freeShippingThreshold ? 0 : standardFee);
    }
}
```

Run `dotnet run`. Request `/shipping/4999` and `/shipping/5000` at the host's listening address to exercise both sides of the free-shipping threshold. The route is an ASP.NET Core minimal API; the dispatcher resolves the registered handler in the request scope. The [Student API tutorial](https://github.com/Cyprincess/Schemata/blob/master/docs/guides/getting-started.md) takes the resource-based approach with a database and standard operations.

## Choose a package

Schemata publishes individual components and **target packages**. A target supplies a set of references and build assets for a project role. Installing a package makes its APIs available; startup code decides which features run.

| Project | Starting package | Other variants |
| --- | --- | --- |
| ASP.NET Core application | [Schemata.Application.Targets](https://www.nuget.org/packages/Schemata.Application.Targets) | `Persisting` adds repositories. `Modular` adds module discovery. `Complex` combines both with resource transports, mapping, validation, identity, security, tenancy and model generation. |
| Shared business library | [Schemata.Business.Targets](https://www.nuget.org/packages/Schemata.Business.Targets) | `Persisting` adds repositories. `Complex` also supplies domain contracts and the SKM generator. |
| Library with startup hooks | [Schemata.Module.Targets](https://www.nuget.org/packages/Schemata.Module.Targets) | `Persisting` adds repositories. `Complex` also supplies domain contracts, SKM and FluentValidation integration. |

Choose one variant per project. A host that needs both repositories and modules can start with [Schemata.Application.Complex.Targets](https://www.nuget.org/packages/Schemata.Application.Complex.Targets). Add a storage provider separately. Applications that already have a host can reference individual components instead.

### Reading a package name

`Schemata.<Domain>.Skeleton` generally contains the domain's contracts. `Foundation` supplies the runtime and registration. A suffix such as `Http`, `Grpc`, `RabbitMq` or `Scheduling` identifies a transport, provider or bridge. The [package inventory](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/packages.md) lists the exact dependencies and exceptions.

For timed business processes, `Schemata.Flow.Foundation` runs the process runtime, `Schemata.Flow.Bpmn` adds the BPMN execution engine, and `Schemata.Flow.Scheduling` connects timer catches to scheduled jobs. A service that runs processes without timers can leave out the scheduling bridge.

## Framework components

### Data and resource APIs

| Component | What it provides |
| --- | --- |
| [Entity and Repository](https://www.nuget.org/packages/Schemata.Entity.Repository) | Entity traits, composable queries, mutation advisors and units of work, with Entity Framework Core and LINQ to DB providers. |
| [Resource](https://www.nuget.org/packages/Schemata.Resource.Foundation) | Canonical names, standard operations and custom methods. HTTP and gRPC adapters bind requests and project results for their respective protocols. |
| [Mapping](https://www.nuget.org/packages/Schemata.Mapping.Foundation) | A common mapping contract with Mapster and AutoMapper adapters, including updates to existing objects. |
| [Validation](https://www.nuget.org/packages/Schemata.Validation.FluentValidation) | FluentValidation integration for request validation. |
| [Expressions](https://www.nuget.org/packages/Schemata.Expressions.Skeleton) | AIP filtering, ordering and CEL implementations with separate parsing and compilation contracts. |
| [Caching](https://www.nuget.org/packages/Schemata.Caching.Skeleton) | Memory and Redis backends with conditional writes and set operations. `Schemata.Entity.Cache` adds repository query caching. |
| [Insight](https://www.nuget.org/packages/Schemata.Insight.Foundation) and [Report](https://www.nuget.org/packages/Schemata.Report.Foundation) | Plan queries across sources, project results and store report snapshots for later retrieval. |

### Accounts, access and usage

| Component | What it provides |
| --- | --- |
| [Identity](https://www.nuget.org/packages/Schemata.Identity.Foundation) | ASP.NET Core Identity stores, user and role managers, registration, sign-in and account operations. |
| [Security](https://www.nuget.org/packages/Schemata.Security.Foundation) | Request authentication and permission policies, instance-access decisions, secret verification and key management. |
| [Authorization](https://www.nuget.org/packages/Schemata.Authorization.Foundation) | Configurable OAuth 2.0 and OpenID Connect server endpoints, applications, grants, tokens and sessions. |
| [SCIM](https://www.nuget.org/packages/Schemata.Scim) | HTTP discovery and provisioning, with separate Identity and Authorization adapters for users, groups and applications. |
| [Tenancy](https://www.nuget.org/packages/Schemata.Tenancy.Foundation) | Tenant resolution and scoped service selection, with adapters for caching, dispatch and actors. |
| [Quota](https://www.nuget.org/packages/Schemata.Quota.Foundation) | Reserve capacity, settle usage and inspect the accounting ledger independently of HTTP rate limiting. |

### Messages, processes and delivery

| Component | What it provides |
| --- | --- |
| [Dispatch](https://www.nuget.org/packages/Schemata.Dispatch) | One dispatcher for commands and queries, in-process by default, with scoped streams and an optional [RabbitMQ adapter](https://www.nuget.org/packages/Schemata.Dispatch.RabbitMq) (with [Schemata.Transport.RabbitMq](https://www.nuget.org/packages/Schemata.Transport.RabbitMq) and Data Protection) for registered requests across hosts; see the [Dispatch guide](https://github.com/Cyprincess/Schemata/blob/master/docs/guides/dispatch.md). |
| [Event](https://www.nuget.org/packages/Schemata.Event.Foundation) | Publish to subscribers in process or through RabbitMQ. Enable optional database-backed subscription matching in Foundation; see the [Event reference](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/event/overview.md). The Entity bridge can deliver pending domain events after commit. |
| [Actor](https://www.nuget.org/packages/Schemata.Actor.Foundation) | Serialize work for a given actor identity and integrate actor turns with events or scheduled messages. |
| [Flow](https://www.nuget.org/packages/Schemata.Flow.Foundation) | Define business processes in C#, persist progress and resume from correlated events or timers. |
| [Scheduling](https://www.nuget.org/packages/Schemata.Scheduling.Foundation) | Persistent one-time, periodic and cron jobs with execution tracking. |
| [Push](https://www.nuget.org/packages/Schemata.Push.Foundation) | Enroll versioned subscriptions, send one notification to an audience, and inspect per-target outcomes. Configure [encrypted Web Push](https://www.nuget.org/packages/Schemata.Push.WebPush), [Standard Webhooks](https://www.nuget.org/packages/Schemata.Push.StandardWebhooks), or [CloudEvents HTTP or NATS](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/push/cloud-events.md) in the host. See the [Push guide](https://github.com/Cyprincess/Schemata/blob/master/docs/guides/push.md) for immediate delivery and the optional scheduling and control surfaces. |

### Composition and code generation

[Core](https://www.nuget.org/packages/Schemata.Core) orders service registration by `Order` and middleware and endpoint configuration by `Priority`. [Modular](https://www.nuget.org/packages/Schemata.Modular) discovers assemblies selected by the host build and invokes their startup hooks. The [built-in feature reference](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/core/built-in-features.md) lists dependencies and ordering.

[Schemata.Advice.Generator](https://www.nuget.org/packages/Schemata.Advice.Generator) generates typed advisor runners and `RunAsync` extensions. [Schemata.Modeling.Generator](https://www.nuget.org/packages/Schemata.Modeling.Generator) compiles `.skm` model declarations into C# during the build. The target packages include the advice generator; the Complex variants also include the modeling generator.

## Architecture choices

**Standard operations or business actions?** Use an update to change editable fields. Give an action such as approving an order its own method and handler when it has distinct permissions, preconditions or side effects. The [business action recipe](https://github.com/Cyprincess/Schemata/blob/master/docs/cookbook/resource-business-action.md) connects a named action to a resource.

**A job or a process?** Schedule a job to expire an unpaid order at a deadline. Use a process when the order must wait for approval or shipment and remember where to resume. [Schemata.Flow.StateMachine](https://www.nuget.org/packages/Schemata.Flow.StateMachine) handles a single active path with exclusive choices and event waits. [Schemata.Flow.Bpmn](https://www.nuget.org/packages/Schemata.Flow.Bpmn) adds parallel branches, subprocesses and compensation within its [executable subset](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/flow/bpmn-engine.md#feature-matrix). Add the engine and Scheduling packages you use explicitly; the target packages do not bundle them.

**Which security checks run?** Registering services gives the host implementations to use. Enable authentication and authorization on the domain builder, then supply the policies and instance-access rules appropriate to the application. Provisioning, sign-in and API access serve different callers. See [access control](https://github.com/Cyprincess/Schemata/blob/master/docs/guides/access-control.md) and [SCIM](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/scim.md).

## Protocol coverage

Schemata implements selected requirements from the [API Improvement Proposals (AIPs)](https://google.aip.dev/general). The [modeling](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/resource/aip-modeling.md#requirement-matrix), [interaction](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/resource/aip-interactions.md) and [business logic](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/resource/aip-business-logic.md) references distinguish HTTP behavior from gRPC behavior and identify the parts an application must supply.

OAuth and OpenID Connect behavior depends on enabled flows, keys, stores and client policy. The [protocol matrix](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/authorization.md#protocol-requirement-matrix) describes the implemented checks and gaps. The [token lifecycle](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/authorization-token-lifecycle.md) explains how issuance, refresh, expiry and revocation interact.

## Documentation and development

- [Guides](https://github.com/Cyprincess/Schemata/blob/master/docs/guides/overview.md) build an application one capability at a time.
- [Cookbook](https://github.com/Cyprincess/Schemata/blob/master/docs/cookbook/overview.md) contains self-contained recipes for common integration tasks.
- [Component reference](https://github.com/Cyprincess/Schemata/blob/master/docs/documents/overview.md) covers configuration, behavior, source locations and extension points.
- [SKM language reference](https://github.com/Cyprincess/Schemata/blob/master/docs/modeling/overview.md) covers model declarations and generated C#.

**Using the packages:** Runtime and target packages support the latest .NET release and the preceding LTS release (currently `net11.0` and `net10.0`). Source generators target `netstandard2.0`.

**Building from source:** Use the SDK specified in [global.json](https://github.com/Cyprincess/Schemata/blob/master/global.json). Initialize the CEL and BPMN submodules before running their conformance projects.

Schemata is [MIT licensed](https://github.com/Cyprincess/Schemata/blob/master/LICENSE). Report a problem or propose a change in the [issue tracker](https://github.com/Cyprincess/Schemata/issues).
