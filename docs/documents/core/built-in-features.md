# Built-in features

Use this table to find the builder call and phase order for a host feature. Activating a feature
registers its startup hooks; package references make the activation methods available.

## Where the code lives

Core feature values are in `src/Schemata.Core/Features/`; extension feature values are in the
listed packages' `src/<package>/Features/` directories. The ordering anchors are in
`src/Schemata.Abstractions/SchemataConstants.cs`, and the Core activation methods are in
`src/Schemata.Core/Extensions/SchemataBuilderExtensions.cs`.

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

Choose an explicit `Order` or `Priority` relative to these values when a custom feature needs to
run before or after a built-in. The runtime sorts by the property value rather than enforcing a
reserved range.

## Built-in features (Schemata.Core)

The core chain starts at `Orders.Base` (100,000,000). Earlier middleware runs before later
middleware on the incoming request.

| Priority    | Feature class                           | `Use*()` method                    | Registers                                                              |
| ----------- | --------------------------------------- | ---------------------------------- | ---------------------------------------------------------------------- |
| 100,000,000 | `SchemataForwardedHeadersFeature`       | `UseForwardedHeaders()`            | `ForwardedHeaders` middleware (`XForwardedFor`, `XForwardedProto`)     |
| 110,000,000 | `SchemataDeveloperExceptionPageFeature` | `UseDeveloperExceptionPage()`      | Developer exception page (Development only)                            |
| 120,000,000 | `SchemataLoggingFeature`                | `UseLogging()`                     | `ILoggingBuilder` services via `AddLogging`                            |
| 130,000,000 | `SchemataHttpLoggingFeature`            | `UseHttpLogging()`                 | HTTP logging services and middleware                                   |
| 140,000,000 | `SchemataW3CLoggingFeature`             | `UseW3CLogging()`                  | W3C logging services and middleware                                    |
| 150,000,000 | `SchemataHttpsFeature`                  | `UseHttps()`                       | `UseHsts` and `UseHttpsRedirection` (non-Development only)             |
| 170,000,000 | `SchemataCookiePolicyFeature`           | `UseCookiePolicy()`                | Cookie policy services and middleware                                  |
| 180,000,000 | `SchemataRoutingFeature`                | `UseRouting()`                     | Routing services and middleware                                        |
| 185,000,000 | `SchemataWellKnownFeature`              | `UseWellKnown()`                   | `/.well-known/` routes (+5M sub-feature of Routing)                    |
| 200,000,000 | `SchemataCorsFeature`                   | `UseCors()`                        | CORS services and middleware                                           |
| 210,000,000 | `SchemataAuthenticationFeature`         | `UseAuthentication()`              | Authentication and authorization services; `UseAuthentication` middleware |
| 212,000,000 | `SchemataAuthorizationFeature`          | _(added by `UseAuthentication()`)_ | `UseAuthorization` middleware                                          |
| 214,000,000 | `SchemataAntiforgeryFeature`            | `UseAntiforgery()`                 | Native antiforgery services and middleware                               |
| 215,000,000 | `SchemataRateLimitingFeature`         | `UseRateLimiting()`                | Rate limiter services and middleware                                   |
| 220,000,000 | `SchemataSessionFeature<T>`             | `UseSession()` / `UseSession<T>()` | Native session services and middleware; pluggable `ISessionStore` |
| 230,000,000 | `SchemataControllersFeature`            | `UseControllers()`                 | MVC controllers via `AddControllers`; maps `MapDefaultControllerRoute` |
| 240,000,000 | `SchemataJsonSerializerFeature`         | `UseJsonSerializer()`              | snake_case JSON, kebab-case enums, long-as-string                      |

`UseControllers()` brings in Routing through a typed dependency. MVC parts marked with
`SchemataExtensionAssemblyAttribute` are removed from automatic discovery; individual features
can opt their controllers back in with `SchemataExtensionPart<T>`.

## Extension features

Extension features usually anchor off `Orders.Extension` (400,000,000), with offsets for
transports and bridges. The table states `Priority`; `Order` matches unless noted.

| Priority    | Package                             | Feature class                                                   | `Use*()` method                           | Registers                                                                                                                                                                                 |
| ----------- | ----------------------------------- | --------------------------------------------------------------- | ----------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 201,000,000 | `Schemata.Transport.Http` | `SchemataTransportHttpFeature` | _(dependency)_ | HTTP exception handling and JSON traits; `src/Schemata.Transport.Http/Features/SchemataTransportHttpFeature.cs` |
| 205,000,000 | `Schemata.Tenancy.Foundation` | `SchemataTenancyFeature<TManager, TTenant, TTenantHost>` | `UseTenancy()` | Tenant middleware and services (`Order` 900,000,000; see [Tenancy](../tenancy.md)) |
| 211,000,000 | `Schemata.Tenancy.Foundation` | `SchemataTenantPrincipalFeature<TTenant>` | _(added by `UseTenancy()`)_ | Principal-stage tenant resolution |
| 400,000,000 | `Schemata.Scim` | `SchemataScimFeature` | _(dependency of SCIM integrations)_ | Shared provisioning services and SCIM error middleware |
| 400,000,000 | `Schemata.Security.Foundation` | `SchemataSecurityFeature` | `UseSecurity()` | Permission providers, selected key and token stores and key material services |
| 420,000,000 | `Schemata.Transport.Grpc` | `SchemataTransportGrpcFeature` | _(dependency)_ | `AddSchemataGrpcTransport()` calls `AddGrpc()` and adds shared interceptors and reflection v1 and v1alpha for mapped services. |
| 430,000,000 | `Schemata.Identity.Foundation`      | `SchemataIdentityFeature<TUser, TRole, TUserClaim, TRoleClaim, TUserLogin, TUserToken, TUserRole, TUserStore, TRoleStore>` | `UseIdentity()`                           | ASP.NET Core Identity with bearer-token authentication, composite auth handler, stores closed on the seven host-selected entity types                                                                                          |
| 430,100,000 | `Schemata.Identity.Scim` | `SchemataIdentityScimFeature<TUser,TRole>` | `UseScim()` on the Identity builder | User and Group provisioning handlers |
| 440,000,000 | `Schemata.Event.Foundation`         | `SchemataEventFeature`                                          | `UseEvent()`                              | Event bus, type registry, producer/consumer builders                                                                                                                                      |
| 450,000,000 | `Schemata.Actor.Foundation`         | `SchemataActorFeature<TActor>`                                  | `UseActor()` / `UseActor<TActor>()` on `SchemataBuilder` | In-process actor system with per-instance mailbox serialization, closed on the persisted actor-state entity |
| 450,100,000 | `Schemata.Actor.Event`              | `SchemataActorEventFeature`                                     | `UseEvent()` on the actor builder          | Bridge: actor + event-bus (+100K)                                                                                                                                                          |
| 450,200,000 | `Schemata.Actor.Scheduling`         | `SchemataActorSchedulingFeature`                                | `UseScheduling()` on the actor builder     | Bridge: actor + scheduler (+200K), durable reminders                                                                                                                                       |
| 460,000,000 | `Schemata.Authorization.Foundation` | `SchemataAuthorizationFeature` (generic) | `UseAuthorization()` | Authorization server; closes the runtime feature using entity types selected by `UseSecurity()` |
| 460,100,000 | `Schemata.Authorization.Identity` | `SchemataAuthorizationIdentityFeature<TUser>` | `UseIdentity<TUser>()` on the authorization builder | Identity integration bridge for the explicitly selected host user type |
| 460,100,000 | `Schemata.Authorization.Scim` | `SchemataAuthorizationScimFeature<TApp>` | `UseScim()` on the Authorization builder | Application provisioning handler |
| 470,000,000 | `Schemata.Mapping.Foundation`       | `SchemataMappingFeature<T>`                                     | `UseMapping()`                            | `ISimpleMapper` implementation as a scoped service                                                                                                                                        |
| 480,000,000 | `Schemata.Scheduling.Foundation`    | `SchemataSchedulingFeature<TJob, TExecution>`                   | `UseScheduling()`                         | `IScheduler`, job registration, request handlers, settlement, and the job-row write gate, closed on the host-selected job/execution types |
| 480,100,000 | `Schemata.Scheduling.Event`         | `SchemataSchedulingEventFeature`                                | `UseEvent()` on the scheduling builder    | Event-publishing job lifecycle observer                                                                                                                                                   |
| 480,200,000 | `Schemata.Scheduling.Http`          | `SchemataSchedulingHttpFeature`                                 | `.MapHttp()` on the scheduling builder     | Scheduling HTTP transport (+200K)                                                                                                                                                          |
| 480,300,000 | `Schemata.Scheduling.Grpc`          | `SchemataSchedulingGrpcFeature`                                 | `.MapGrpc()` on the scheduling builder     | Scheduling gRPC transport (+300K)                                                                                                                                                          |
| 490,000,000 | `Schemata.Flow.Foundation`          | `SchemataFlowFeature<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource, TEffectIntent>` | `UseFlow()`                               | Process engine, process registry, closed on the host-selected persisted row types |
| 490,050,000 | `Schemata.Flow.StateMachine` | `SchemataFlowStateMachineFeature` | `UseStateMachine()` on the Flow builder | State-machine engine registration (`Order` 489,999,999) |
| 490,060,000 | `Schemata.Flow.Bpmn` | `SchemataFlowBpmnFeature` | `UseBpmn()` on the Flow builder | BPMN subset engine registration (`Order` 489,999,999) |
| 490,100,000 | `Schemata.Flow.Http`                | `SchemataFlowHttpFeature`                                       | `MapHttp()` on the flow builder           | Flow HTTP transport (+100K)                                                                                                                                                                |
| 490,200,000 | `Schemata.Flow.Grpc`                | `SchemataFlowGrpcFeature`                                       | `MapGrpc()` on the flow builder           | Flow gRPC transport (+200K)                                                                                                                                                                |
| 490,300,000 | `Schemata.Flow.Event`               | `SchemataFlowEventFeature`                                      | `UseEvent()` on the flow builder          | Bridge: Flow + Event (+300K)                                                                                                                                                              |
| 490,400,000 | `Schemata.Flow.Scheduling`          | `SchemataFlowSchedulingFeature`                                 | `UseScheduling()` on the flow builder     | Bridge: Flow + Scheduling (+400K)                                                                                                                                                          |
| 490,600,000 | `Schemata.Flow.Actor`               | `SchemataFlowActorFeature`                                      | `UseActor()` on the flow builder           | Bridge: Flow + Actor (+600K)                                                                                                                                                              |
| 500,000,000 | `Schemata.Resource.Foundation`      | `SchemataResourceFeature`                                       | `UseResource()`                           | Resource advisor pipeline; entities are registered explicitly                                                                                                                              |
| 500,100,000 | `Schemata.Resource.Http`            | `SchemataHttpResourceFeature`                                   | `.MapHttp()` on `SchemataResourceBuilder` | Dynamic MVC controller generation                                                                                                                                                         |
| 500,200,000 | `Schemata.Resource.Grpc`            | `SchemataGrpcResourceFeature`                                   | `.MapGrpc()` on `SchemataResourceBuilder` | Code-first gRPC services via protobuf-net                                                                                                                                                 |
| 510,000,000 | `Schemata.Insight.Foundation`       | `SchemataInsightFeature`                                        | `UseInsight()`                            | Federated query planning and execution over resource entities                                                                                                                              |
| 510,100,000 | `Schemata.Insight.Http`             | `SchemataInsightHttpFeature`                                    | `.MapHttp()` on the insight builder        | Insight HTTP transport (+100K)                                                                                                                                                            |
| 510,200,000 | `Schemata.Insight.Grpc`             | `SchemataInsightGrpcFeature`                                    | `.MapGrpc()` on the insight builder        | Insight gRPC transport (+200K)                                                                                                                                                            |
| 520,000,000 | `Schemata.Push.Foundation`          | `SchemataPushFeature`                                           | `UsePush()`                               | Push notification fan-out                                                                                                                                                                  |
| 520,100,000 | `Schemata.Push.Http` | `SchemataPushHttpFeature` | `MapHttp()` on the Push builder | Push HTTP control plane |
| 520,200,000 | `Schemata.Push.Grpc` | `SchemataPushGrpcFeature` | `UseGrpc()` on the Push builder | Push gRPC control plane |
| 520,400,000 | `Schemata.Push.Scheduling`          | `SchemataPushSchedulingFeature`                                 | `UseScheduling()` on the push builder      | Deferred push dispatch through the scheduler (+400K)                                                                                                                                       |
| 520,600,000 | `Schemata.Push.Actor` | `SchemataPushActorFeature` | `UseActor()` on the Push builder | Per-subscription serialization |
| 530,000,000 | `Schemata.Report.Foundation`        | `SchemataReportFeature<TReport, TSnapshot, TChunk>`             | `UseReport()`                             | Report definitions, snapshots, generation                                                                                                                                                 |
| 530,100,000 | `Schemata.Report.Http`              | `SchemataReportHttpFeature`                                     | `.MapHttp()` on the report builder         | Report HTTP transport (+100K)                                                                                                                                                             |
| 530,200,000 | `Schemata.Report.Grpc`              | `SchemataReportGrpcFeature`                                     | `.MapGrpc()` on the report builder         | Report gRPC transport (+200K)                                                                                                                                                             |
| 530,400,000 | `Schemata.Report.Foundation`        | `SchemataReportSchedulingFeature<TReport, TSnapshot, TChunk, TJob, TExecution>` | `UseScheduling()` on the report builder    | Report scheduling (+400K)                                                                                                                                                                |
| 530,600,000 | `Schemata.Report.Actor` | `SchemataReportActorFeature` | `UseActor()` on the Report builder | Per-report serialization |
| 540,000,000 | `Schemata.Modular`                  | `SchemataModulesFeature<TProvider, TRunner>`                    | `UseModular()`                            | Module discovery via `IModulesProvider`, lifecycle via `IModulesRunner`                                                                                                                   |
| 550,000,000 | `Schemata.Quota.Foundation`       | `SchemataQuotaAccountingFeature`                                | `UseQuotaAccounting()`                    | Durable weighted accounts, reservations, settlement ledger, lazy expiry, and optional scheduler triggers                                                                                 |
| 550,100,000 | `Schemata.Quota.Http`             | `SchemataQuotaHttpFeature`                                      | `.MapHttp()` on the quota builder         | Authenticated quota reserve, settlement, and ledger endpoints (+100K)                                                                                                                     |
| 550,200,000 | `Schemata.Quota.Grpc`             | `SchemataQuotaGrpcFeature`                                      | `.MapGrpc()` on the quota builder         | Code-first quota reserve, settlement, and ledger service (+200K)                                                                                                                          |

Authorization's anchor is `SchemataAuthorizationOrders.Feature` in
`src/Schemata.Authorization.Foundation/Features/SchemataAuthorizationFeature.cs`.
Resource declaration emission uses the service finalizer phase, independently of the
HTTP and gRPC endpoint features.

## Activation pattern

Select features on the `SchemataBuilder` in the `UseSchemata` callback. Domain methods such as
`UseResource()` return a domain builder where you select transports. Numeric ordering controls
the phases; equal order values, deferred configuration delegates and check-only dependency
diagnostics still depend on registration order. [Getting started](../../guides/getting-started.md#configure-the-application)
shows a complete HTTP resource host.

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
| `SchemataAuthorizationFeature` | `SchemataAuthenticationFeature`, `SchemataTransportHttpFeature`; its selection phase additionally requires an explicitly registered security feature |
| `SchemataResourceFeature` | `SchemataRoutingFeature`; operation handlers separately require an `ISimpleMapper` registration |
| `SchemataScimFeature` | `SchemataTransportHttpFeature` |
| `SchemataFlowHttpFeature`        | `SchemataFlowFeature`, `SchemataHttpResourceFeature`                                                   |
| `SchemataFlowGrpcFeature`        | `SchemataFlowFeature`, `SchemataGrpcResourceFeature`                                                   |
| `SchemataFlowEventFeature`       | `SchemataFlowFeature`, `SchemataEventFeature`                                                          |
| `SchemataFlowSchedulingFeature`  | `SchemataFlowFeature`, `SchemataSchedulingFeature`                                                     |
| `SchemataSchedulingEventFeature` | `SchemataSchedulingFeature`, `SchemataEventFeature`                                                    |
| `SchemataHttpResourceFeature`    | `SchemataResourceFeature`, `SchemataTransportHttpFeature`                                              |
| `SchemataGrpcResourceFeature`    | `SchemataResourceFeature`, `SchemataTransportGrpcFeature`                                              |
| `SchemataQuotaHttpFeature`       | `SchemataQuotaAccountingFeature`, `SchemataTransportHttpFeature`                                       |
| `SchemataQuotaGrpcFeature`       | `SchemataQuotaAccountingFeature`, `SchemataTransportGrpcFeature`                                       |

## See also

- [Feature system](feature-system.md) explains `Order`, `Priority` and dependency checks.
- [JSON serialization](json-serialization.md) explains the serializer and HTTP trait projection.
- [Error model](error-model.md) describes the HTTP exception handler and gRPC interceptor.
