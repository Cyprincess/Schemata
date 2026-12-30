# Component reference

Use [Packages](packages.md) to select dependencies and [Transport surfaces](transport-surfaces.md) to find the HTTP or gRPC entry point. For a walkthrough, start with the [guides](../guides/overview.md). For an integration task, choose a [recipe](../cookbook/overview.md).

## Host and dispatch

| Area | Reference |
| --- | --- |
| [Core](core/overview.md) | [Feature lifecycle](core/feature-system.md), [built-in features](core/built-in-features.md), [JSON](core/json-serialization.md), [errors](core/error-model.md) |
| [Modules](modules.md) | Discovery, runner selection and startup hooks |
| [Advice](advice/overview.md) | [Pipeline](core/advice-pipeline.md), [runtime](advice/runtime.md), [generator](advice/generator.md) |
| [Dispatch](dispatch/overview.md) | Request dispatch and [stream enumeration](dispatch/streams.md) |
| [Actors](actor/overview.md) | Turns, activation and persistence |
| [Events](event/overview.md) | [Dispatch pipeline](event/dispatch-pipeline.md), [providers](event/providers.md), [pending entity events](entity/pending-events.md) |

## Data and resources

| Area | Reference |
| --- | --- |
| [Entities](entity/overview.md) | [Traits](entity/traits.md), [ownership](repository/ownership.md) |
| [Repositories](repository/overview.md) | [Queries](repository/query-pipeline.md), [mutations](repository/mutation-pipeline.md), [unit of work](repository/unit-of-work.md), [providers](repository/providers.md) |
| [Caching](caching/overview.md) | [Redis](caching/redis.md), [query cache](entity/query-cache.md), [repository integration](repository/caching.md) |
| [Mapping](mapping/overview.md) | [AutoMapper](mapping/automapper.md), [Mapster](mapping/mapster.md) |
| [Expressions](expressions/overview.md) | [AIP filters](expressions/aip.md), [CEL](expressions/cel.md), [pushdown](expressions/pushdown.md), [custom languages](expressions/custom-language.md) |
| [Resources](resource/overview.md) | [Naming](resource/resource-naming.md), [filtering](resource/filtering.md), [HTTP](resource/http-transport.md), [gRPC](resource/grpc-transport.md) |
| Operation pipelines | [Create](resource/create-pipeline.md), [read](resource/read-pipeline.md), [update](resource/update-pipeline.md), [delete](resource/delete-pipeline.md), [custom methods](resource/custom-methods.md) |
| AIP requirements by transport | [Modeling](resource/aip-modeling.md#requirement-matrix), [interactions](resource/aip-interactions.md), [business logic](resource/aip-business-logic.md) |

## Identity and policy

| Area | Reference |
| --- | --- |
| Request policy | [Validation](validation.md), [security](security.md), [tenancy](tenancy.md) |
| Accounts and provisioning | [Identity](identity.md), [SCIM](scim.md), [SCIM surface matrix](scim-surface-matrix.md) |
| OAuth and OpenID Connect | [Authorization server](authorization.md), [protocol requirements](authorization.md#protocol-requirement-matrix), [token lifecycle](authorization-token-lifecycle.md) |
| [Quota](quota/overview.md) | [Accounting](quota/accounting.md), [algorithms](quota/algorithms.md), [transports](quota/transports.md) |

## Processes and delivery

| Area | Reference |
| --- | --- |
| [Flow](flow/overview.md) | [Model](flow/ast.md), [DSL](flow/dsl.md), [validation](flow/validator.md), [runtime](flow/runtime.md) |
| Flow engines | [Engine](flow/engine.md), [state machine](flow/state-machine.md), [BPMN feature matrix](flow/bpmn-engine.md#feature-matrix), [inclusive merge](flow/bpmn-inclusive-merge.md) |
| Flow integrations | [Events](flow/event.md), [timers](flow/scheduling.md), [HTTP](flow/http.md), [gRPC](flow/grpc.md) |
| [Scheduling](scheduling/overview.md) | [Triggers](scheduling/triggers.md), [jobs](scheduling/jobs.md), [persistence](scheduling/persistence.md), [events](scheduling/event-integration.md), [HTTP](scheduling/http.md), [gRPC](scheduling/grpc.md) |
| [Push](push/overview.md) | [Control plane](push/control-plane.md), [subscriptions](push/subscriptions.md), [delivery and Web Push](push/dispatch.md), [Standard Webhooks](push/standard-webhooks.md), [CloudEvents](push/cloud-events.md) |

## Queries and reports

| Area | Reference |
| --- | --- |
| [Insight](insight/overview.md) | [Planning](insight/planning.md), [drivers](insight/drivers.md), [transports](insight/transports.md) |
| [Report](report/overview.md) | [Definitions](report/definitions.md), [generation](report/generation.md), [snapshots](report/snapshots.md), [scheduling](report/scheduling.md), [transports](report/transports.md) |
