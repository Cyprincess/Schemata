# Guides

Start with a .NET 10 or .NET 11 SDK and [build the Student HTTP API](getting-started.md). Follow one path at a time. Each guide starts from a working example and ends with a way to check the result.

## Build a resource API

1. [Design a resource](aip-resource-design.md) and choose its name and operations.
2. [Group writes in a unit of work](unit-of-work.md).
3. [Separate stored entities from request and response models](object-mapping.md).
4. [Handle concurrent updates](concurrency-and-freshness.md).
5. [Filter, order and page through results](filtering-and-pagination.md).
6. [Cache queries](query-caching.md) and [validate input](validation.md).
7. [Expose the API over gRPC](grpc-transport.md) alongside HTTP.

## Manage callers and tenants

Start with [Identity](identity.md). Follow [Access control](access-control.md) for permissions and row visibility, or [Authorization](authorization.md) to configure an OAuth and OpenID Connect server. Use [Multi-tenancy](multi-tenancy.md) to select a tenant for a request.

## Coordinate work

- [Messaging](messaging.md): send a request to a handler.
- [Event bus](event-bus.md): notify subscribers.
- [Actors](actor.md): serialize work for one actor identity.
- [Flow](flow.md): describe and run a process.
- [Scheduling](scheduling.md): trigger a job later or on a schedule.
- [Push](push.md): send notifications to subscribers.

## Query, report and package

Build a query with [Insight](insight.md), then use [Reports](report.md) to store and read snapshots. Follow [Modular](modular.md) to move part of an application into a module.

For a specific integration, choose a [cookbook recipe](../cookbook/overview.md). For runtime behavior and configuration, use the [component reference](../documents/overview.md).
