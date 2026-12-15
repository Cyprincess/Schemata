# Built-in Features

This is the authoritative priority table. Schemata orders its middleware pipeline and service
registration through **features** that implement `ISimpleFeature` (usually by extending
`FeatureBase`). Each feature declares a `Priority` — and optionally a separate `Order` — and is
activated by a `Use*()` extension on `SchemataBuilder`.

Activation snippets are source-traced configuration fragments and were not executed as standalone
applications. Their host project must import ASP.NET Core builder and dependency-injection extensions.

## Where the code lives

| Package                 | Key files                                               |
| ----------------------- | ------------------------------------------------------- |
| `Schemata.Core`         | `Features/FeatureBase.cs`, `Features/ISimpleFeature.cs` |
| `Schemata.Core`         | `Features/Schemata*Feature.cs` (the built-in chain)     |
| `Schemata.Abstractions` | `SchemataConstants.cs` (`Orders`)                       |

## Ordering model

`Priority` controls the order of `ConfigureApplication` and `ConfigureEndpoints`. `Order`
controls `ConfigureServices` and defaults to `Priority` (via `FeatureBase.Order => Priority`). A
feature overrides `Order` separately only when DI registration must land at a different position
than middleware.

`SchemataConstants.Orders` anchors the chains:

| Constant    | Value       | Purpose                                             |
| ----------- | ----------- | --------------------------------------------------- |
| `Base`      | 100,000,000 | Anchor for built-in core features                   |
| `Extension` | 400,000,000 | Anchor for extension feature chains (`Base + 300M`) |
| `Max`       | 900,000,000 | Terminal anchor for features that must run last     |

The range `[100_000_000, 900_000_000]` is reserved for built-in and extension features. User
features pick values outside it.

## Built-in features (Schemata.Core)

The core chain starts at `Orders.Base` (100M). Source constants in
`src/Schemata.Core/Features/Schemata*Feature.cs` define the values below. Transport.Http and
Transport.Grpc sit at 180.1M and 180.2M after CORS; Tenancy request resolution sits at 181M before
authentication, and principal rebinding sits at 190.1M.

| Priority    | Feature class                           | `Use*()` method                    | Registers                                                              |
| ----------- | --------------------------------------- | ---------------------------------- | ---------------------------------------------------------------------- |
| 100,000,000 | `SchemataForwardedHeadersFeature`       | `UseForwardedHeaders()`            | `ForwardedHeaders` middleware (`XForwardedFor`, `XForwardedProto`)     |
| 110,000,000 | `SchemataDeveloperExceptionPageFeature` | `UseDeveloperExceptionPage()`      | Developer exception page (Development only)                            |
| 120,000,000 | `SchemataLoggingFeature`                | `UseLogging()`                     | `ILoggingBuilder` services via `AddLogging`                            |
| 130,000,000 | `SchemataHttpLoggingFeature`            | `UseHttpLogging()`                 | HTTP logging services and middleware                                   |
| 140,000,000 | `SchemataW3CLoggingFeature`             | `UseW3CLogging()`                  | W3C logging services and middleware                                    |
| 150,000,000 | `SchemataHttpsFeature`                  | `UseHttps()`                       | `UseHsts` and `UseHttpsRedirection` (non-Development only)             |
| 160,000,000 | `SchemataCookiePolicyFeature`           | `UseCookiePolicy()`                | Cookie policy services and middleware                                  |
| 170,000,000 | `SchemataRoutingFeature`                | `UseRouting()`                     | Routing services and middleware                                        |
| 170,100,000 | `SchemataWellKnownFeature`              | `UseWellKnown()`                   | `/.well-known/` routes (+100K sub-feature of Routing)                  |
| 180,000,000 | `SchemataCorsFeature`                   | `UseCors()`                        | CORS services and middleware                                           |
| 180,100,000 | _(Transport.Http — extension, see below)_ |                                  |                                                                        |
| 180,200,000 | _(Transport.Grpc — extension, see below)_ |                                  |                                                                        |
| 181,000,000 | _(Tenancy — extension, see below)_      |                                    |                                                                        |
| 190,000,000 | `SchemataAuthenticationFeature`         | `UseAuthentication()`              | Authentication and authorization services; `UseAuthentication` and `UseAuthorization` middleware (Tenancy inserts principal rebinding between them) |
| 190,100,000 | _(Tenancy principal rebind — extension, when Core authentication feature is absent)_ | | |
| 200,000,000 | `SchemataAntiforgeryFeature`            | `UseAntiforgery()`                 | Native antiforgery services and middleware                             |
| 210,000,000 | `SchemataRateLimitingFeature`           | `UseRateLimiting()`                | Rate limiter services and middleware                                   |
| 220,000,000 | `SchemataSessionFeature<T>`             | `UseSession()` / `UseSession<T>()` | Native session services and middleware; pluggable `ISessionStore`      |
| 230,000,000 | `SchemataControllersFeature`            | `UseControllers()`                 | MVC controllers via `AddControllers`; maps `MapDefaultControllerRoute` |
| 240,000,000 | `SchemataJsonSerializerFeature`         | `UseJsonSerializer()`              | snake_case JSON, kebab-case enums, long-as-string                      |

`SchemataControllersFeature` carries `[DependsOn<SchemataRoutingFeature>]`. It also strips every
`Schemata.*` `AssemblyPart` from MVC's `ApplicationPartManager`; expose a controller from a
`Schemata.*` assembly by registering a `SchemataExtensionPart<T>`. `SchemataHttpLoggingFeature`
can log request and response bodies, so it carries PII warnings.

## Extension features

Extension features usually anchor off `Orders.Extension` (400M), with smaller offsets for
transports and bridges. Transport.Http and Tenancy run inside the core middleware range;
Tenancy registers its services at `Orders.Max`.

| Priority    | Package                             | Feature class                                                   | `Use*()` method                           | Registers                                                                                                                                                                                 |
| ----------- | ----------------------------------- | --------------------------------------------------------------- | ----------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 180,100,000 | `Schemata.Transport.Http`           | `SchemataTransportHttpFeature`                                  | _(dependency)_                            | HTTP exception handling and JSON traits; `src/Schemata.Transport.Http/Features/SchemataTransportHttpFeature.cs` |
| 180,200,000 | `Schemata.Transport.Grpc`           | `SchemataTransportGrpcFeature`                                  | _(auto-pulled)_                           | `AddCodeFirstGrpc` with the exception-mapping interceptor, protobuf-net traits, gRPC reflection |
| 181,000,000 | `Schemata.Tenancy.Foundation`       | `SchemataTenancyFeature<TManager, TTenant, TTenantHost>`        | `UseTenancy()`                            | Tenant manager, context accessor, scope factory, provider cache, request middleware. **`Order` overridden to `Orders.Max` (900M)** so services register last while middleware runs early. |
| 190,100,000 | `Schemata.Tenancy.Foundation`       | `SchemataTenantPrincipalFeature<TTenant>`                       | _(dependency)_                            | Principal-stage tenant resolution (inlined between `UseAuthentication` and `UseAuthorization` when `SchemataAuthenticationFeature` is active) |
| 400,000,000 | `Schemata.Security.Foundation`      | `SchemataSecurityFeature`                                       | `UseSecurity()`                           | Default `IAccessProvider<,>` and `IEntitlementProvider<,>` open-generic fallbacks                                                                                                         |
| 410,000,000 | `Schemata.Identity.Foundation`      | `SchemataIdentityFeature<TUser, TRole, TUserClaim, TRoleClaim, TUserLogin, TUserToken, TUserRole, TUserStore, TRoleStore>` | `UseIdentity()`                           | ASP.NET Core Identity with bearer-token authentication, composite auth handler, stores closed on the seven host-selected entity types                                                                                          |
| 410,100,000 | `Schemata.Identity.Scim`            | `SchemataIdentityScimFeature<TUser,TRole>`                      | `UseScim()` on the Identity builder       | User and Group provisioning handlers (+100K) |
| 420,000,000 | `Schemata.Event.Foundation`         | `SchemataEventFeature`                                          | `UseEvent()`                              | Event bus, type registry, producer/consumer builders                                                                                                                                      |
| 430,000,000 | `Schemata.Actor.Foundation`         | `SchemataActorFeature<TActor>`                                  | `UseActor()` / `UseActor<TActor>()` on `SchemataBuilder` | In-process actor system with per-instance mailbox serialization, closed on the persisted actor-state entity |
| 430,100,000 | `Schemata.Actor.Event`              | `SchemataActorEventFeature`                                     | `UseEvent()` on the actor builder         | Bridge: actor + event-bus (+100K)                                                                                                                                                         |
| 430,200,000 | `Schemata.Actor.Scheduling`         | `SchemataActorSchedulingFeature`                                | `UseScheduling()` on the actor builder    | Bridge: actor + scheduler (+200K), durable reminders                                                                                                                                      |
| 440,000,000 | `Schemata.Authorization.Foundation` | `SchemataAuthorizationFeature<TApp, TAuth, TScope, TSubjectMapping, TSecurity, TToken>` | `UseAuthorization()`                      | Authorization server core, token validation, entity stores, advisors; the token type comes from the registered security feature |
| 440,100,000 | `Schemata.Authorization.Identity`   | `SchemataAuthorizationIdentityFeature<TUser>`                   | `UseIdentity<TUser>()` on the authorization builder | Identity integration bridge for the explicitly selected host user type |
| 440,200,000 | `Schemata.Authorization.Scim`       | `SchemataAuthorizationScimFeature<TApp>`                        | `UseScim()` on the Authorization builder  | Application provisioning handler (+200K) |
| 450,000,000 | `Schemata.Mapping.Foundation`       | `SchemataMappingFeature<T>`                                     | `UseMapping()`                            | `ISimpleMapper` implementation as a scoped service                                                                                                                                        |
| 460,000,000 | `Schemata.Scheduling.Foundation`    | `SchemataSchedulingFeature<TJob, TExecution>`                   | `UseScheduling()`                         | `IScheduler`, job registration, request handlers, settlement, and the job-row write gate, closed on the host-selected job/execution types |
| 460,100,000 | `Schemata.Scheduling.Event`         | `SchemataSchedulingEventFeature`                                | `UseEvent()` on the scheduling builder    | Event-publishing job lifecycle observer                                                                                                                                                   |
| 460,200,000 | `Schemata.Scheduling.Http`          | `SchemataSchedulingHttpFeature`                                 | `.MapHttp()` on the scheduling builder    | Scheduling HTTP transport (+200K)                                                                                                                                                         |
| 460,300,000 | `Schemata.Scheduling.Grpc`          | `SchemataSchedulingGrpcFeature`                                 | `.MapGrpc()` on the scheduling builder    | Scheduling gRPC transport (+300K)                                                                                                                                                         |
| 470,000,000 | `Schemata.Flow.Foundation`          | `SchemataFlowFeature<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource, TEffectIntent>` | `UseFlow()`                               | Process engine, process registry, closed on the host-selected persisted row types |
| 470,100,000 | `Schemata.Flow.StateMachine`        | `SchemataFlowStateMachineFeature`                               | `UseStateMachine()` on the flow builder   | Default state-machine engine on Flow (+100K)                                                                                                                                              |
| 470,200,000 | `Schemata.Flow.Bpmn`                | `SchemataFlowBpmnFeature`                                       | `UseBpmn()` on the flow builder           | Multi-token executable BPMN subset engine on Flow (+200K) |
| 470,300,000 | `Schemata.Flow.Http`                | `SchemataFlowHttpFeature`                                       | `MapHttp()` on the flow builder           | Flow HTTP transport (+300K)                                                                                                                                                               |
| 470,400,000 | `Schemata.Flow.Grpc`                | `SchemataFlowGrpcFeature`                                       | `MapGrpc()` on the flow builder           | Flow gRPC transport (+400K)                                                                                                                                                               |
| 470,500,000 | `Schemata.Flow.Event`               | `SchemataFlowEventFeature`                                      | `UseEvent()` on the flow builder          | Bridge: Flow + Event (+500K)                                                                                                                                                              |
| 470,600,000 | `Schemata.Flow.Scheduling`          | `SchemataFlowSchedulingFeature`                                 | `UseScheduling()` on the flow builder     | Bridge: Flow + Scheduling (+600K)                                                                                                                                                         |
| 470,700,000 | `Schemata.Flow.Actor`               | `SchemataFlowActorFeature`                                      | `UseActor()` on the flow builder          | Bridge: Flow + Actor (+700K)                                                                                                                                                              |
| 480,000,000 | `Schemata.Resource.Foundation`      | `SchemataResourceFeature`                                       | `UseResource()`                           | Resource advisor pipeline; entities are registered explicitly                                                                                                                             |
| 480,100,000 | `Schemata.Resource.Http`            | `SchemataHttpResourceFeature`                                   | `.MapHttp()` on `SchemataResourceBuilder` | Dynamic MVC controller generation                                                                                                                                                         |
| 480,200,000 | `Schemata.Resource.Grpc`            | `SchemataGrpcResourceFeature`                                   | `.MapGrpc()` on `SchemataResourceBuilder` | Code-first gRPC services via protobuf-net                                                                                                                                                 |
| 490,000,000 | `Schemata.Insight.Foundation`       | `SchemataInsightFeature`                                        | `UseInsight()`                            | Federated query planning and execution over resource entities                                                                                                                             |
| 490,100,000 | `Schemata.Insight.Http`             | `SchemataInsightHttpFeature`                                    | `.MapHttp()` on the insight builder       | Insight HTTP transport (+100K)                                                                                                                                                            |
| 490,200,000 | `Schemata.Insight.Grpc`             | `SchemataInsightGrpcFeature`                                    | `.MapGrpc()` on the insight builder       | Insight gRPC transport (+200K)                                                                                                                                                            |
| 500,000,000 | `Schemata.Push.Foundation`          | `SchemataPushFeature`                                           | `UsePush()`                               | Push notification fan-out                                                                                                                                                                 |
| 500,100,000 | `Schemata.Push.Http`                | `SchemataPushHttpFeature`                                       | `MapHttp()` on the Push builder           | Push HTTP control plane (+100K) |
| 500,200,000 | `Schemata.Push.Grpc`                | `SchemataPushGrpcFeature`                                       | `MapGrpc()` on the Push builder           | Push gRPC control plane (+200K) |
| 500,300,000 | `Schemata.Push.Scheduling`          | `SchemataPushSchedulingFeature`                                 | `UseScheduling()` on the push builder     | Deferred push dispatch through the scheduler (+300K)                                                                                                                                      |
| 500,400,000 | `Schemata.Push.Actor`               | `SchemataPushActorFeature`                                      | `UseActor()` on the Push builder          | Per-subscription serialization (+400K) |
| 510,000,000 | `Schemata.Report.Foundation`        | `SchemataReportFeature<TReport, TSnapshot, TChunk>`             | `UseReport()`                             | Report definitions, snapshots, generation                                                                                                                                                 |
| 510,100,000 | `Schemata.Report.Http`              | `SchemataReportHttpFeature`                                     | `.MapHttp()` on the report builder        | Report HTTP transport (+100K)                                                                                                                                                             |
| 510,200,000 | `Schemata.Report.Grpc`              | `SchemataReportGrpcFeature`                                     | `.MapGrpc()` on the report builder        | Report gRPC transport (+200K)                                                                                                                                                             |
| 510,300,000 | `Schemata.Report.Foundation`        | `SchemataReportSchedulingFeature<TReport, TSnapshot, TChunk, TJob, TExecution>` | `UseScheduling()` on the report builder   | Report scheduling (+300K)                                                                                                                                                                 |
| 510,400,000 | `Schemata.Report.Actor`             | `SchemataReportActorFeature`                                    | `UseActor()` on the Report builder        | Per-report serialization (+400K) |
| 520,000,000 | `Schemata.Modular`                  | `SchemataModulesFeature<TProvider, TRunner>`                    | `UseModular()`                            | Module discovery via `IModulesProvider`, lifecycle via `IModulesRunner`                                                                                                                   |
| 530,000,000 | `Schemata.Quota.Foundation`         | `SchemataQuotaAccountingFeature`                                | `UseQuotaAccounting()`                    | Durable weighted accounts, reservations, settlement ledger, lazy expiry, and optional scheduler triggers                                                                                  |
| 530,100,000 | `Schemata.Quota.Http`               | `SchemataQuotaHttpFeature`                                      | `.MapHttp()` on the quota builder         | Authenticated quota reserve, settlement, and ledger endpoints (+100K)                                                                                                                     |
| 530,200,000 | `Schemata.Quota.Grpc`               | `SchemataQuotaGrpcFeature`                                      | `.MapGrpc()` on the quota builder         | Code-first quota reserve, settlement, and ledger service (+200K)                                                                                                                          |
| 540,000,000 | `Schemata.Scim`                     | `SchemataScimFeature`                                           | _(auto-pulled)_                           | Shared SCIM discovery, controllers, and protocol error-handling middleware                                                                                                                |

Extension constants live in each package's `Features/` directory. Authorization's anchor is
`SchemataAuthorizationOrders.Feature` in `Schemata.Authorization.Foundation/Features/SchemataAuthorizationFeature.cs`.
Flow.StateMachine and Push.Http compute `Priority` directly from their parent anchor. The remaining
rows use `DefaultPriority`; generic features forward their non-generic anchor where one exists.

## Activation pattern

Because features sort by `Priority` at startup, `Use*()` call order does not change the pipeline:

```csharp
var builder = WebApplication.CreateBuilder(args)
    .UseSchemata(schema => {
        schema.UseForwardedHeaders();
        schema.UseLogging();
        schema.UseHttps();
        schema.UseRouting();
        schema.UseCors();
        schema.UseAuthentication(auth => auth.AddJwtBearer());
        schema.UseControllers();
        schema.UseJsonSerializer();
    });
```

Some extension features return a sub-builder:

```csharp
builder.UseSchemata(schema => {
    schema.UseResource()
          .MapHttp()
          .MapGrpc();
});
```

## Feature dependencies

Declared via `[DependsOn<T>]` (typed, auto-registers), `[DependsOn(typeof(SomeFeature))]` (type
reference, check-only; open generics such as `typeof(SchemataMappingFeature<>)` match any closed
instantiation), or `[DependsOn("type.name")]` (string, check-only):

| Feature                          | Depends on                                                                                             |
| -------------------------------- | ------------------------------------------------------------------------------------------------------ |
| `SchemataControllersFeature`     | `SchemataRoutingFeature`                                                                               |
| `SchemataWellKnownFeature`       | `SchemataRoutingFeature`                                                                               |
| `SchemataSessionFeature<T>`      | `SchemataCookiePolicyFeature`                                                                          |
| `SchemataTransportHttpFeature`   | `SchemataDeveloperExceptionPageFeature`, `SchemataControllersFeature`, `SchemataJsonSerializerFeature` |
| `SchemataTransportGrpcFeature`   | `SchemataRoutingFeature`                                                                               |
| `SchemataIdentityFeature`        | `SchemataAuthenticationFeature`, `SchemataTransportHttpFeature`                                        |
| `SchemataAuthorizationFeature`   | `SchemataAuthenticationFeature`, `SchemataTransportHttpFeature`, `SchemataWellKnownFeature`            |
| `SchemataResourceFeature`        | `SchemataRoutingFeature`, `SchemataMappingFeature<>`                                                 |
| `SchemataFlowFeature`            | `SchemataEventFeature`                                                                                 |
| `SchemataFlowHttpFeature`        | `SchemataFlowFeature`, `SchemataHttpResourceFeature`                                                   |
| `SchemataFlowGrpcFeature`        | `SchemataFlowFeature`, `SchemataGrpcResourceFeature`                                                   |
| `SchemataFlowEventFeature`       | `SchemataFlowFeature`, `SchemataEventFeature`                                                          |
| `SchemataFlowSchedulingFeature`  | `SchemataFlowFeature`, `SchemataSchedulingFeature`                                                     |
| `SchemataSchedulingEventFeature` | `SchemataSchedulingFeature`, `SchemataEventFeature`                                                    |
| `SchemataHttpResourceFeature`    | `SchemataResourceFeature`, `SchemataTransportHttpFeature`                                              |
| `SchemataGrpcResourceFeature`    | `SchemataResourceFeature`, `SchemataTransportGrpcFeature`                                              |
| `SchemataQuotaHttpFeature`       | `SchemataQuotaAccountingFeature`, `SchemataTransportHttpFeature`                                       |
| `SchemataQuotaGrpcFeature`       | `SchemataQuotaAccountingFeature`, `SchemataTransportGrpcFeature`                                       |

## Design rationale

The 10M stride leaves room for a user feature to slot between any two top-level features. Sub-features
stack above their parent anchor in uniform `+100K` increments (for example `WellKnown` at `Routing + 100K`,
`Transport.Http` / `Transport.Grpc` at `Cors + 100K` / `+ 200K`, and domain engines, transports, and bridges
above each extension anchor). `SchemataTenancyFeature` sits at `Cors + 1M` (`181M`) so request-stage tenant
resolution stays after CORS and transports and before authentication.

## Caveats

- `AddFeature` deduplicates by `RuntimeTypeHandle`. `SchemataSessionFeature<MyStore>` and
  `SchemataSessionFeature<OtherStore>` both register.
- `HasFeature(typeof(SchemataSessionFeature<>))` is the open-generic check, matching any closed
  instantiation.
- A feature added during another feature's `ConfigureServices` is picked up by
  `ConfigureApplication` and `ConfigureEndpoints` only if it was in the sorted list when `Invoke`
  ran.

## See also

- [Feature System](feature-system.md) — `Order` vs `Priority`, `DependsOn`, lifecycle
- [JSON Serialization](json-serialization.md) — `SchemataJsonSerializerFeature`
- [Error Model](error-model.md) — `SchemataTransportHttpFeature` exception handler
