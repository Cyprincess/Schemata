# Insight

Insight executes federated read queries. A `QueryInsightRequest` binds named sources, joins, transformations, selections, and paging data; HTTP and gRPC submit the same request through `IRequestDispatcher`.

## Where the code lives

- `src/Schemata.Insight.Foundation/SchemataInsightBuilder.cs` configures sources, drivers, and query options.
- `src/Schemata.Insight.Foundation/Handlers/DefaultQueryInsightHandler.cs` owns query dispatch into planning and execution.
- `src/Schemata.Insight.Foundation/Security/InsightSecurityGate.cs` resolves source access and entitlement providers.

## Packages

| Package | Role |
| --- | --- |
| `Schemata.Insight.Skeleton` | Query wire contracts, source catalog contracts, drivers, plans, and entities |
| `Schemata.Insight.Foundation` | Builder, planning, execution, catalog implementations, and `InsightSecurityGate` |
| `Schemata.Insight.Http` / `Schemata.Insight.Grpc` | HTTP controller and gRPC service activation |

## Startup

`UseInsight()` configures Insight sources and the execution pipeline. Call `WithAuthentication()`
on its builder to require an authenticated user on mapped query endpoints, optionally naming a
registered scheme. Source access is configured independently through the source type's security
providers.

`MapHttp()` and `MapGrpc()` are concrete Insight transport extensions. Each activates its domain transport feature; shared transport behavior comes from that feature's dependencies.

## Dispatch and advisors

`QueryInsightRequest` is a query. The dispatcher constructs `AdviceContext`, composes registered `IRequestPipelineAdvisor<QueryInsightRequest,QueryInsightResponse>` wraps, and invokes `DefaultQueryInsightHandler`.

The handler builds an `InsightPlanContext` containing the request and mutable plan, runs ordered `IInsightPlanAdvisor` rewrites, then executes its final `Plan`. `PlanExecutor` runs `IInsightSourceAdvisor` for each source. `PlanExecutor.ExecuteAsync` and `MaterializeAsync` require an `AdviceContext` parameter; the executor never constructs one.

Register `IRequestPipelineAdvisor<QueryInsightRequest,QueryInsightResponse>` for request-wide rejection or response shaping. Register `IInsightPlanAdvisor` or `IInsightSourceAdvisor` for work that requires the plan or source binding.

## Source security

The repository driver invokes `InsightSecurityGate.AuthorizeAsync<TEntity>` before it runs the
backend query. The gate resolves `IAccessProvider<TEntity, QueryInsightRequest>` and
`IEntitlementProvider<TEntity, QueryInsightRequest>`. An access provider can reject the source; an
entitlement provider can restrict the entity query before projection. A missing provider adds no
restriction. Custom drivers own enforcement for their sources.

## See also

- [Planning](planning.md)
- [Drivers](drivers.md)
- [Transports](transports.md)
- [Security](../security.md)
- [Messaging](../messaging/overview.md)
