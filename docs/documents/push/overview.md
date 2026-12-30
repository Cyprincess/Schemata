# Push

Submit one `PushNotification` to an audience. The host installs providers; Push selects authorized subscription bindings and uses the provider registered for each. Each provider projects the same business content into its protocol. The HTTP and gRPC control APIs expose the same submission and per-target results.

## Where the code lives

| Package | Key files |
| --- | --- |
| `Schemata.Push.Skeleton` | `PushNotification.cs`, `PushContent.cs`, `PushDelivery.cs`, `PushResult.cs`, `FixedTarget.cs`, `Commands/SendPushRequest.cs`, `Advisors/IPushDeliveryAdvisor.cs`, `Advisors/IPushDeliveryObserver.cs`, `IPushService.cs`, `IPushTargetResolver.cs`, `IPushTransport.cs`, `IPushRetryPolicy.cs`, `IPushSubscriptionManager.cs`, `Control/PushControlRequests.cs`, `Control/IPushControlPolicy.cs`, `Control/IPushSubscriptionControlPolicy.cs` |
| `Schemata.Push.Foundation` | `Extensions/ServiceCollectionExtensions.cs`, `Builders/SchemataPushBuilder.cs`, `Handlers/SendPushHandler.cs`, `Handlers/DeliverPushHandler.cs`, `Handlers/PushControlHandler.cs`, `Jobs/PushDispatchJob.cs`, `SubscriptionTargets.cs`, `PushDestinationPolicy.cs`, `PushHttpHandler.cs` |
| `Schemata.Push.Http`, `Schemata.Push.Grpc` | `Controllers/PushController.cs`, `PushControlGrpcService.cs`, `PushControlModels.cs`, `PushGrpcModel.cs` |
| `Schemata.Push.WebPush` | `Extensions/WebPushBuilderExtensions.cs`, `WebPushRegistrationValidator.cs`, `WebPushLifetime.cs`, `WebPushTransport.cs`, `WebPushEncryption.cs`, `IWebPushCredentials.cs` |
| `Schemata.Push.StandardWebhooks` | `StandardWebhooksBuilder.cs`, `StandardWebhookRequest.cs`, `StandardWebhookSigning.cs`, `StandardWebhookTransport.cs`, `StandardWebhookVerification.cs` |
| `Schemata.Push.CloudEvents` | `CloudEventProjection.cs`, `JsonCloudEventFormat.cs`, `CloudEventsTransport.cs`, `Http/HttpCloudEventRequest.cs`, `Http/CloudEventsHttpBinding.cs`, `Http/WebHooks/CloudEventsWebHookBinding.cs` |
| `Schemata.Push.CloudEvents.Nats` | `NatsCloudEventBinding.cs`, `NatsPublisher.cs` |
| `Schemata.Push.Actor` | `Features/SchemataPushActorFeature.cs` |

## Activation

| Goal | Entry point | Additional requirements |
| --- | --- | --- |
| Send immediately, enqueue, or schedule from application code | `UsePush()` in `builder.UseSchemata(...)`, or `AddSchemataPush()` on the service collection | Install the desired providers and their delivery transports; enroll subscriptions through Push. |
| Store versioned endpoint bindings | `IPushSubscriptionManager` and `ISubscriptionTargets` | Register a repository, provision the subscription table, and supply a resource-name advisor. |
| Expose subscription and send controls | `MapHttp()` and/or `UseGrpc()` on the Push builder | Reference the corresponding adapter packages and configure [control security](control-plane.md#trust-boundary) and control policies separately. |
| Send browser notifications | `AddWebPush()` on the Push builder | Reference `Schemata.Push.WebPush`, configure VAPID signing keys and register the browser's [protected endpoint and keys](subscriptions.md). See [Web Push delivery](dispatch.md#web-push-delivery). |
| Send signed Standard Webhooks | `AddStandardWebhooks()` on the Push builder | Enable a signing scheme and enroll protected endpoint material. See [Standard Webhooks](standard-webhooks.md). |
| Send CloudEvents | `AddCloudEvents().UseHttp()`, `.UseHttpWebHooks()`, or `.UseNats()` | Install the binding and enroll its protected destination with binding metadata. HTTP and HTTP Web Hooks ship in `Schemata.Push.CloudEvents`. See [CloudEvents](cloud-events.md). |
| Defer queued or scheduled sends | `schema.UseScheduling()` on the host | Install `Schemata.Scheduling.Foundation` and configure its execution store. `UsePush()` registers `PushDispatchJob` (`schemata.push.send`) automatically. See [delivery modes and scheduling](dispatch.md#delivery-modes-and-scheduling). |
| Retry confirmed transient send failures | `UseDeliveryBackoff(PushBackoff)` on the Push builder | Opt in to [one policy across transports](dispatch.md#enable-automatic-retries) for queued and scheduled deliveries. |
| Serialize repeated enrollments and revocations | `UseActor()` on the Push builder | Install `Schemata.Push.Actor` and activate the host's [actor system](../actor/overview.md). |

`UsePush()` selects `SchemataPushSubscription`. Use `UsePush<TPushSubscription>()` or `AddSchemataPush<TPushSubscription>()` with one host-selected derived type and register the repository for that exact type. Push activation alone does not register generic resource CRUD endpoints.

## Extension points

- `AddCustomTargets<TResolver>(provider, kind)` registers a third-party interpretation of a named `CustomTarget`. The four built-in audiences use the subscription bindings managed by Push.
- `AddTransport<TTransport>(provider)` registers a scoped transport under an ordinal provider key. Each invocation handles one `PushAttempt`.
- Callers construct `PushContent` directly with its contract name, media type, and payload bytes alongside the built-in `bytes`, `text`, and `json` constants.
- Implement keyed `IPushContentResolver` services to materialize deferred content references at execution time and `IPushLifetime` to bound provider TTLs.
- Use [delivery advisors and observers](dispatch.md#extension-points) for per-target execution policy and results. Use the [control security hooks](control-plane.md#extension-points) for external caller authorization.
- Business code submits through `IPushService`. Trusted enrollment and maintenance use `IPushSubscriptionManager`; its principal-based membership methods run the same authorized actions as the control plane.

## See also

- [Push guide](../../guides/push.md)
- [Control plane](control-plane.md)
- [Dispatch and Web Push delivery](dispatch.md)
- [Standard Webhooks](standard-webhooks.md)
- [CloudEvents](cloud-events.md)
- [Subscriptions](subscriptions.md)
