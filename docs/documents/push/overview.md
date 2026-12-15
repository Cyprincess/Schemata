# Push

Push fans one `PushContext` out to every registered `IPushTransport`. Each transport decides whether it owns the target and returns a `TransportResult`; `IPushService.SendAsync` yields the collected results.

## Packages

| Package | Role |
| --- | --- |
| `Schemata.Push.Skeleton` | Push contracts, targets, transports, results, subscriptions, and shared control requests/policies |
| `Schemata.Push.Http` | HTTP binding for subscription and send control requests |
| `Schemata.Push.Grpc` | gRPC binding for subscription and send control requests |
| `Schemata.Push.Foundation` | Push service, subscription manager, builder, feature, and shared control handler |
| `Schemata.Push.Scheduling` | Deferred push delivery through Scheduling |

## Startup

```csharp
builder.UseSchemata(schema => {
    schema.UsePush()
          .AddTransport<SignalRPushTransport>()
          .AddTransport<FcmPushTransport>();
});
```

The feature registers `IPushService`, `IPushSubscriptionManager`, and the `SchemataPushSubscription` resource. An active Resource HTTP or gRPC transport exposes the subscription resource.
`AddSchemataPushHttp()` and `AddSchemataPushGrpc()` expose the owner-derived subscription and send
control endpoints over HTTP and gRPC; see [Control plane](control-plane.md).


The control handler owns action authorization, subscription owner resolution, required input
validation, target/default options, and secret-free subscription results. Local management callers
dispatch the same requests with a trusted principal. Application-internal `IPushService` and
`IPushSubscriptionManager` remain the entry points for background dispatch and explicit-owner
subscription work.

Control messages retain arbitrary JSON values, including null. Missing priority uses Normal;
explicit Low remains Low. See [Control plane](control-plane.md) for binding and duration contracts.

## Dispatch

`DefaultPushService` creates `SendPushRequest` and sends it through `IRequestDispatcher`. A registered `IRequestPipelineAdvisor<SendPushRequest,ImmutableArray<TransportResult>>` wraps fan-out. A wrap can short-circuit by returning an empty immutable array without calling its continuation. `SendPushHandler` invokes all resolved transports and collects one result per transport.

Implement a closed request-pipeline advisor for request-wide Push gates, rate limiting, auditing, or response shaping. Register it through `TryAddEnumerable`.

## Scheduled delivery

`UseScheduling()` on `SchemataPushBuilder` activates the Push Scheduling bridge. It serializes a context, triggers a Scheduling job, and returns a durable operation envelope. Immediate sends still dispatch through the Push request pipeline.

## Subscription links

`Schemata.Push.Foundation/Linking/PushLinkContributor.cs` consumes `IPushLinkResult` on both list
response shapes. It emits the list self relation and provider-filtered alternatives from provider
names only. HTTP projects the registered subscription list route with a provider query parameter;
gRPC projects `/schemata.push.v1.PushControl/List` with a `provider` input attribute.
Provider credentials never enter link inputs. A filtered list offers an all-providers alternative.
Send, delete, and unregistered provider operations have no generated links.

## See also

- [Dispatch](dispatch.md)
- [Subscriptions](subscriptions.md)
- [Scheduling](../scheduling/overview.md)
