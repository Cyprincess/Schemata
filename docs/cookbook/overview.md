# Cookbook

Choose a recipe by the outcome you need. For a first application, start with the [Student API guide](../guides/getting-started.md).

## Model and expose data

- [Register a resource and map its endpoints](adding-a-resource.md)
- [Route a child resource by canonical name](canonical-name-routing.md)
- [Implement a business action](resource-business-action.md)
- [Recover a soft-deleted record](soft-delete-and-recovery.md)
- [Apply ownership and row access rules](ownership-and-row-acl.md)
- [Use multiple mapping engines](multi-engine-mapping.md)
- [Cache results with Redis](distributed-cache.md)
- [Query multiple sources](federated-query.md)

## Coordinate background work

- [Publish domain events after commit](domain-events.md)
- [Connect the event bus to RabbitMQ](rabbitmq-event-bus.md)
- [Serialize process work with actors](actor-process-serialization.md)
- [Resume a process from an event](flow-with-events.md) or [a timer](flow-with-timers.md)
- [Schedule a cron job](cron-jobs.md) or [a report](scheduled-report.md)
- [Deliver push notifications](push-notifications.md)

## Extend a host

- [Set up an OpenID Connect server](oidc-server.md)
- [Resolve tenants and select a data store](multi-tenant-cookbook.md)
- [Register a custom advisor](custom-advisor.md)
- [Add an expression language](custom-expression-language.md)
- [Package a module](module-packaging.md)
