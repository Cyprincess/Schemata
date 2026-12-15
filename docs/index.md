# Schemata

Schemata is a .NET framework for modular ASP.NET Core applications. A host selects features with `UseSchemata`. Business libraries define models and operations; modules can contribute services and endpoints.

## Start building

- [Build a Student API](guides/getting-started.md) with HTTP routes and persistence.
- [Choose a package](documents/packages.md) for a host, a business library or a module.
- [Design a resource](guides/aip-resource-design.md) before choosing request and response types.
- [Generate models with SKM](modeling/overview.md) when the schema lives in `.skm` files.

## Find a contract

| Question | Reference |
| --- | --- |
| What runs at startup? | [Feature lifecycle](documents/core/feature-system.md) and [activation and priorities](documents/core/built-in-features.md) |
| Where should a policy run? | [Request dispatch](documents/messaging/overview.md), [security](documents/security.md) and [repository mutations](documents/repository/mutation-pipeline.md) |
| Which operations are exposed? | [Transport surfaces](documents/transport-surfaces.md) and [resource interactions by transport](documents/resource/aip-interactions.md) |
| What belongs to my identity provider or client? | [OAuth and OpenID Connect](documents/authorization.md#protocol-requirement-matrix) and [SCIM surface matrix](documents/scim-surface-matrix.md) |
| Which process constructs can run? | [Flow](documents/flow/overview.md) and [BPMN feature matrix](documents/flow/bpmn-engine.md#feature-matrix) |

Browse the [guides](guides/overview.md) for a learning path, the [cookbook](cookbook/overview.md) for individual scenarios, or the [component reference](documents/overview.md) for configuration and extension points.
