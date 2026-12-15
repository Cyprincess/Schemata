# Custom Methods

Custom methods give a resource or collection a named action. `ResourceMethodAttribute` associates a verb, handler, scope and optional HTTP method with the entity. Register the resource explicitly to publish the method.

## Where the code lives

| Concern | Source |
| --- | --- |
| Method registration and dispatch | `src/Schemata.Resource.Foundation/Extensions/ServiceCollectionExtensions.cs`, `src/Schemata.Resource.Foundation/ResourceMethodOperationHandler.cs` |
| Restore and permanent deletion | `src/Schemata.Resource.Foundation/UndeleteHandler.cs`, `src/Schemata.Resource.Foundation/Handlers/ExpungeHandler.cs` |
| Criteria-based deletion | `src/Schemata.Resource.Foundation/PurgeHandler.cs`, `src/Schemata.Resource.Foundation/PurgeFilter.cs`, `src/Schemata.Resource.Foundation/PurgeJob.cs` |
| Scheduling operation resources | `src/Schemata.Scheduling.Foundation/SchedulingResourceRegistration.cs`, `src/Schemata.Scheduling.Foundation/WaitOperationHandler.cs`, `src/Schemata.Scheduling.Skeleton/OperationMapper.cs`, `src/Schemata.Abstractions/Resource/RawJsonConverter.cs` |

## Declaring a method

This example declares a read-only preview for a repository-backed `Book`. Add the types below and register `Use<Book>()` on the Resource builder with the chosen transports. Configure `Uid` as the repository key and seed a book with its canonical name before calling the instance method.

```csharp
using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;

[CanonicalName("books/{book}")]
[ResourceMethod("previewLabel", typeof(PreviewBookLabelHandler), Method = ResourceHttpMethod.Get)]
public sealed class Book : ICanonicalName, IIdentifier
{
    public Guid Uid { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
}

public sealed class PreviewBookLabelRequest : IQuery<PreviewBookLabelResponse>, IRequestPrincipal, ICanonicalName
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class PreviewBookLabelResponse : ICanonicalName
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Label { get; set; }
}

public sealed class PreviewBookLabelHandler
    : IRequestHandler<PreviewBookLabelRequest, PreviewBookLabelResponse>
{
    public Task<PreviewBookLabelResponse> HandleAsync(PreviewBookLabelRequest request, AdviceContext context,
        CancellationToken ct = default)
        => Task.FromResult(new PreviewBookLabelResponse {
            CanonicalName = request.CanonicalName,
            Label = $"Book: {request.CanonicalName}",
        });
}
```

The registered handler implements `IRequestHandler<TRequest,TResponse>`. The request implements `IRequest<TResponse>` through `IQuery<TResponse>` or `ICommand<TResponse>`, and `IRequestPrincipal`. The response implements `ICanonicalName`. For an instance action, use `ICanonicalName` on the request to receive the route target over HTTP or carry it in gRPC `name`.

| Scope | HTTP route | gRPC RPC |
| --- | --- | --- |
| Instance | `/v1/{collectionPath}/{name}:{verb}` | `{Verb}{Singular}` |
| Collection | `/v1/{collectionPath}:{verb}` | `{Verb}{Singular}` |

`POST` is the default and binds the DTO from the body; `ResourceHttpMethod.Get` instead binds the DTO from the query. Use `GET` only for read-only actions. A registered collection method on a nested resource still has the parent path in its route, but the adapter does not copy it to the DTO. Use application binding or validation when the route parent must be authoritative. Stateless actions without a resource or collection require a separate endpoint.

## Dispatch path

HTTP and gRPC dispatch `ResourceMethodRequest<TEntity,TRequest,TResponse>` with the selected verb, addressed target, payload and caller. Activated authentication and coarse authorization evaluate that envelope before handler stages. The registered method resolves its scope and runs request advisors. An instance method binds the canonical target, queries with entitlement predicates and includes tombstones in the load. For missing rows it applies the [missing-target policy](read-pipeline.md#access-and-missing-targets); for present rows it runs the entity stage, including access and freshness if installed. Collection methods skip instance query, entitlement and entity stages. The operation sets the inner request's principal before dispatching the application handler.

An eligible custom request needs both `ICanonicalName` and `IRequestIdentification` for [idempotency](create-pipeline.md#idempotency). An advisor that handles the request before the business handler is reached does not certify a write. Once the business handler is reached, an ordinary non-null response marks the invocation committed for replay purposes; a null response is treated as no write. This convention does not observe a custom handler's database transaction. Commit durable effects before returning a result and do not return null after writing. If the handler fails after it is reached, the wrap cannot infer rollback from the exception.

## Built-in actions and operations

An `ISoftDelete` resource can register these actions. A restricted operation list must allow the corresponding operation for the built-in handler to be added; an explicitly registered verb of the same name takes precedence.

| Action | HTTP | gRPC | Handler behavior |
| --- | --- | --- | --- |
| Undelete | `POST` instance `:undelete`; returns the updated detail, or `204` on no write. | `Undelete{Singular}` returns the registered detail, default-initialized if absent. | Restores an existing tombstone by clearing `DeleteTime` and `PurgeTime`. An active row returns `ALREADY_EXISTS`. |
| Expunge | `POST` instance `:expunge`; returns an empty resource response object. | `Expunge{Singular}` returns `EmptyResourceResponse`, not `google.protobuf.Empty`. | Requires a tombstone; an active row returns `FAILED_PRECONDITION`. The default mutation physically removes the row. |
| Purge | `POST` collection `:purge` with `filter`, optional `language`, `parent` and `force` in the body. | `Purge{Singular}` takes the equivalent protobuf request fields. | Requires a scheduler; returns a Schemata operation for a job. The job compiles the filter again, scopes it to the supplied parent, and selects only tombstones. |

Purge requires a nonblank filter or the exact wildcard `*`. It uses the configured expression compiler directly, without List's residual planning. With `force` omitted or false, the job counts matches and takes up to 100 sample rows without deleting or specifying a sample order. A forced job reports the initial matching count, leaves the sample empty, and commits removals in batches of 100. The count is not a receipt of rows actually removed, and a later batch failure does not undo earlier commits.

When the matching Scheduling transport is installed, poll the operation resource by its returned canonical name (`operations/{operation}` for the default execution entity). Scheduling registers Get/List/Delete and the `cancel` and `wait` custom actions for execution resources. `wait` can return a still-pending operation when its wait expires; inspect `done` before reading the terminal `response` or `error`. The HTTP serializer writes `response.output` as parsed JSON when the stored text is valid JSON, otherwise as a string. gRPC keeps that field as a string. This is a Schemata resource contract, not [AIP-151](https://google.aip.dev/151) and not `google.longrunning.Operation`. See [Scheduling gRPC](../scheduling/grpc.md).

## Extension points

Add `IResourceMethodRequestAdvisor<TEntity,TRequest,TResponse>` for pre-load policy or `IResourceMethodAdvisor<TEntity,TRequest,TResponse>` for policy requiring a loaded instance. They receive `ResourceMethodExecution<TEntity,TRequest,TResponse>`. To short-circuit, set `execution.Response` and return `AdviseResult.Handle`; register the advisor with enumerable DI registration.

## See also

- [HTTP transport](http-transport.md)
- [gRPC transport](grpc-transport.md)
- [Resource business action recipe](../../cookbook/resource-business-action.md)
