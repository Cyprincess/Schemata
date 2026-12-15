# Push

Push hands one `PushContext` to each registered delivery transport. A transport decides whether to handle the target and reports its outcome. The HTTP and gRPC control APIs are separate adapters for managing subscriptions and requesting a send.

## Where the code lives

| Package | Key files |
| --- | --- |
| `Schemata.Push.Skeleton` | `PushContext.cs`, `IPushTransport.cs`, `IPushService.cs`, `IPushSubscriptionManager.cs`, `Control/PushControlRequests.cs` |
| `Schemata.Push.Foundation` | `Extensions/ServiceCollectionExtensions.cs`, `Builders/SchemataPushBuilder.cs`, `Handlers/SendPushHandler.cs`, `Handlers/PushControlHandler.cs` |
| `Schemata.Push.Http`, `Schemata.Push.Grpc` | `Controllers/PushController.cs`, `PushControlGrpcService.cs`, `PushGrpcModel.cs` |
| `Schemata.Push.WebPush` | `Extensions/WebPushBuilderExtensions.cs`, `WebPushTransport.cs`, `WebPushEncryption.cs` |
| `Schemata.Push.Scheduling`, `Schemata.Push.Actor` | `Handlers/SchedulePushHandler.cs`, `Runtime/PushDispatchJob.cs`, `Features/SchemataPushActorFeature.cs` |

## Activation

| Goal | Entry point | Additional requirements |
| --- | --- | --- |
| Send immediately from application code | `UsePush()` in `builder.UseSchemata(...)`, or `AddSchemataPush()` on the service collection | Register at least one delivery transport to send anything. |
| Store endpoint addresses | `IPushSubscriptionManager` | Register a repository, provision the subscription table, and supply a resource-name advisor. |
| Expose subscription and send controls | `MapHttp()` and/or `UseGrpc()` on the Push builder | Reference the corresponding adapter packages and configure [control security](control-plane.md#trust-boundary) separately. |
| Send browser notifications | `AddWebPush()` on the Push builder | Reference `Schemata.Push.WebPush`, configure VAPID keys, and store browser-issued subscription addresses and keys. |
| Defer a send | `UseScheduling()` on the Push builder | Install `Schemata.Push.Scheduling`, activate the host scheduler and configure its execution store. See [scheduled delivery](dispatch.md#scheduled-delivery). |
| Serialize subscription writers by address | `UseActor()` on the Push builder | Install `Schemata.Push.Actor` and activate the host's [actor system](../actor/overview.md). |

`UsePush()` selects `SchemataPushSubscription`. Use `UsePush<TPushSubscription>()` or `AddSchemataPush<TPushSubscription>()` with one host-selected derived type and register the repository for that exact type. Push activation alone does not register generic resource CRUD endpoints.

## Extension points

- `AddTransport<T>()` registers a scoped `IPushTransport` in the fan-out collection. A transport can use Push subscriptions, keep its own connection state, or delegate delivery to a provider.
- Wrap `SendPushRequest` to enforce application-wide send rules, inspect outcomes, or block dispatch. Use the [control security hooks](control-plane.md#extension-points) for permission to invoke a management action.
- Use `IPushService` and `IPushSubscriptionManager` only inside a trusted application boundary. Both bypass the control-specific permission checks.

## See also

- [Push guide](../../guides/push.md)
- [Control plane](control-plane.md)
- [Dispatch and Web Push delivery](dispatch.md)
- [Subscriptions](subscriptions.md)
