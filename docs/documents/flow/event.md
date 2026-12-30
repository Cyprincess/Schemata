# Flow event integration

`Schemata.Flow.Event` bridges BPMN message and signal catches to the event bus. As a process
transitions, `FlowEventCatchHandler` keeps `IRepository<SchemataEventSubscription>` in sync with
the catches the instance is waiting on. When a matching event reaches a consumption scope with
`MatchDynamic(FlowConstants.EventSubscriptions.Kind)`, `FlowEventHandler` wakes waiting instances through
`DeliverMatchedCatchRequest` and the local `IRequestExecutor` in `Schemata.Flow.Foundation`. The
same package also publishes process lifecycle notifications through `ProcessEventLifecycleObserver`.

## Where the code lives

| Package                     | Key files                                                                                                                                                                                                                                                                                                                                                                                                                              |
| --------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Flow.Event`       | `Features/SchemataFlowEventFeature.cs`, `Events/ProcessStartedEvent.cs`, `Events/ProcessCompletedEvent.cs`, `Events/ProcessFailedEvent.cs`, `Events/TransitionMadeEvent.cs`, `Handlers/FlowEventCatchHandler.cs`, `Handlers/FlowEventHandler.cs`, `Runtime/ProcessEventLifecycleObserver.cs`, `Extensions/FlowEventBuilderExtensions.cs` |
| `Schemata.Flow.Foundation`  | `Commands/DeliverMatchedCatchRequest.cs`, `Handlers/DefaultDeliverMatchedCatchHandler.cs`, `Handlers/FlowHandlerSupport.cs` |
| `Schemata.Flow.Skeleton`    | `FlowConstants.cs`, `Runtime/IFlowCatchHandler.cs`, `Observers/FlowTransitionContext.cs`, `Runtime/FlowEventMatcher.cs`, `Runtime/IProcessLifecycleObserver.cs` |
| `Schemata.Event.Skeleton`   | `EventSubscriptionMatch.cs`, `EventConsumptionScope.cs`, `IDynamicEventHandler.cs`, `IEventSubscriptionSource.cs`, `IEventHandler.cs` |
| `Schemata.Event.Foundation` | `Entities/SchemataEventSubscription.cs`, `Runtime/RepositoryEventSubscriptionSource.cs`, `Extensions/EventBuilderRepositoryExtensions.cs` |

## Activation

`UseEvent()` chains off the `SchemataFlowBuilder` that `UseFlow` returns. Explicitly opt the target
event consumption scope into dynamic Flow matching with `.MatchDynamic(FlowConstants.EventSubscriptions.Kind)`:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.Skeleton;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseEvent()
          .UseProducer(p => p.UseInProcess())
          .UseConsumer(c => c.UseInProcess().MatchDynamic(FlowConstants.EventSubscriptions.Kind));
    schema.UseFlow()
          .UseStateMachine()
          .UseEvent()
          .Use<OrderProcess>();
});
```

`UseEvent()` adds `SchemataFlowEventFeature`, priority `SchemataFlowFeature.DefaultPriority + 500_000`
= `470_500_000`. The feature declares `[DependsOn<SchemataFlowFeature>]` and
`[DependsOn<SchemataEventFeature>]`, installs the default repository subscription source
(`UseRepositorySubscriptions()`) unless the application supplies its own source. Configure the
producer and consumer transports, a repository for `SchemataEventSubscription` that can join the
Flow unit of work, and application resource naming advisors for persisted entities.

## Feature registration

`SchemataFlowEventFeature.ConfigureServices` registers `RepositoryEventSubscriptionSource` via
`UseRepositorySubscriptions()`, adds `FlowEventCatchHandler`, `ProcessEventLifecycleObserver`, and
`FlowEventHandler` through `TryAddEnumerable`, and registers the four
[lifecycle event names](#processeventlifecycleobserver).

`FlowEventCatchHandler` reconciles the subscription repository before a transition commits.
`ProcessEventLifecycleObserver` publishes process lifecycle events after persistence.
`FlowEventHandler` wakes waiting instances when the bus dispatches a dynamically matched event.
`FlowEventMatcher` lives in `Schemata.Flow.Skeleton`, so both engines apply the same matching rule to
boundary events, event-based branches, and intermediate catches.

## FlowEventCatchHandler

`FlowEventCatchHandler` is an `IFlowCatchHandler`: it claims the `Message` and `Signal` catch kinds,
and its `ArmAsync` runs inside the transition's unit of work, before the process row is persisted.
It resolves `IEventSubscriptionSource`, `IRepository<SchemataEventSubscription>`, and
`IResourceMutation<SchemataEventSubscription>` only when a transition actually enters or leaves a
message or signal catch. The scoped handler joins the repository to `context.UnitOfWork` and writes through
`IResourceMutation<SchemataEventSubscription>`. Flow commits or rolls back the process, tokens, and
subscriptions together. If an application advisor vetoes a required create, update, or delete, the
bridge throws `FailedPreconditionException`. An already-correct row or an already-absent removal
needs no write.

### Subscription lifecycle

1. **Remove old subscriptions** when `PreviousWaitingAtName` changed or an active token left its
   host activity (including terminal cancellation on the host). Message rows remove immediately;
   broadcast signal rows are deleted only when the last live owner leaves the catch or host.
2. **Add or update active subscriptions** when the token waits on an intermediate catch or
   event-based gateway, or sits `Active` on an activity with boundary message/signal catches.
3. **Stage within the unit of work** using a per-unit-of-work staged lookup table so multiple
   transitions in the same transaction observe prior staged creates, updates, and deletions without
   committing early. The scoped handler clears that write set at commit or rollback. Use a separate
   service scope for each concurrent Flow operation.

The handler walks `ProcessDefinition.AllElements`, so nested intermediate catches, event-based
gateway branches, and boundary message/signal catches attached to active hosts each maintain their
rows.

### Subscription format

`FlowEventCatchHandler` writes `SchemataEventSubscription` rows with `Kind = FlowConstants.EventSubscriptions.Kind`
(`"flow"`) and `Element` set to the concrete BPMN catch element name:

- **Message:** one row per process, element, and token. Publishers fill both
  `FlowConstants.EventSubscriptions.ProcessKey` (`"flow-process"`) and
  `FlowConstants.EventSubscriptions.TokenKey` (`"flow-token"`) with the target canonical names.
  The subscription compares the two keys and values ordinally.
- **Signal:** one row per process and element, with a null token and an initially empty correlation
  filter. An application add advisor can narrow it. Adding another waiting owner or reconciling
  the row’s identity retains the filter; the row is removed when the final owner leaves.

## FlowEventHandler and DeliverMatchedCatchRequest

`FlowEventHandler` implements `IEventHandler<IEvent>` and `IDynamicEventHandler`
(`SubscriptionKind = FlowConstants.EventSubscriptions.Kind`), so `EventConsumer` invokes it only when the
current consumption scope matched at least one `"flow"` subscription.

1. It reads the match projection passed to `IEventHandler<IEvent>.HandleAsync`, keeps entries
   with `Kind == "flow"`, and groups them by `(Target, Token, EventType)` with a deduplicated set of
   non-empty `Element` names per group.
2. It captures `MessageContext` from `advice.ServiceProvider` and uses
   `IMessageExecutionScopeRunner` to open an independent restored scope for each group.
3. Inside each restored scope, it resolves `IRequestExecutor` and calls
   `StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>` directly, passing the in-memory
   event object as `Payload` without converting to JSON, creating a synthetic principal, or going
   through the public `IRequestDispatcher.SendAsync`.
4. When `Schemata.Flow.Actor` is installed, `DeliverMatchedCatchRequest` implements `IProcessScoped`
   and routes to the same per-process mailbox (`ActorId("flow", processCanonicalName)`) as
   `CompleteActivityRequest`, `DeliverSignalRequest`, and `RunTimerRequest`. Without `Flow.Actor`,
   the local executor runs `DefaultDeliverMatchedCatchHandler` directly.

Inside the write transaction (`ProcessPersistence.ExecuteAsync`), `DefaultDeliverMatchedCatchHandler`
loads the process's pinned definition version and current tokens. It selects the engine's live
matches whose elements belong to `request.Elements`. Message delivery requires one match on the
addressed token. A BPMN parallel event-based gateway can consume multiple authorized signal
matches for the same token in one fork. An obsolete element returns `NoLongerWaiting` when no
match remains. After each token advances, remaining candidates are rechecked against the new
snapshot.

Finding an active catch does not evaluate its guard. The state-machine engine evaluates the actual
payload only when firing the matched catch. If no candidate advances and at least one live catch
refuses its payload, the result is `ConditionNotMet`. `Delivered` means a transition committed.
`FlowEventHandler` treats both `NoLongerWaiting` and `ConditionNotMet` as normal completion,
propagates cancellation, and rethrows actual delivery errors. See [consumer settlement](../event/providers.md#consumer-validation-settlement-and-dead-letter-routing).

## ProcessEventLifecycleObserver

`ProcessEventLifecycleObserver` implements `IProcessLifecycleObserver`. It publishes Flow lifecycle
notifications to `IEventBus` using the process entity as the source snapshot. `FlowConstants.Events`
defines their stable wire names:

| Observer method         | Wire name                       | Published event         | Payload                                                                         |
| ----------------------- | ------------------------------- | ----------------------- | ------------------------------------------------------------------------------- |
| `OnStartedAsync`        | `schemata/flow/process.started` | `ProcessStartedEvent`   | `ProcessCanonicalName`, `DefinitionName`, `DefinitionVersion` |
| `OnTransitionedAsync`   | `schemata/flow/transition.made` | `TransitionMadeEvent`   | `ProcessCanonicalName`, `FromStateName`, `ToStateName`                              |
| `OnTerminatedAsync`     | `schemata/flow/process.completed` | `ProcessCompletedEvent` | `ProcessCanonicalName`, `DefinitionName`, `DefinitionVersion` |
| `OnFailedAsync`         | `schemata/flow/process.failed`  | `ProcessFailedEvent`    | `ProcessCanonicalName`, `DefinitionName`, `DefinitionVersion`, `ErrorMessage` |

The Flow runtime calls lifecycle observers after commits and logs observer exceptions. A failed
observer does not roll back a transition that already committed.

## Extension points

- Implement `IFlowCatchHandler` and register via `TryAddEnumerable` to add subscription logic.
- Implement `IFlowTransitionAdvisor` and register via `TryAddEnumerable` to observe or reject a
  transition without owning a catch kind.
- Implement `IProcessLifecycleObserver` and register via `TryAddEnumerable` to publish additional
  process lifecycle notifications after Flow commits.

## Caveats

- A scope must enable `MatchDynamic(FlowConstants.EventSubscriptions.Kind)` to invoke
  `FlowEventHandler`. A static-only scope skips the subscription source entirely. A typed handler
  may still receive the same event; see the [Event dispatch pipeline](../event/dispatch-pipeline.md#consume-path).
- Duplicate delivery protection guarantees that an event whose wait already left will not advance a
  different element or trigger an event subprocess; it does not deduplicate separate wait cycles if
  the same element is later re-entered and re-matched.
- Because in-process event publication awaits consumption, do not publish an in-process event that
  re-enters the same Flow actor turn while that turn is still open.
- Subscription ids use the `flow:{processCanonicalName}:{elementName}:{token|broadcast}` format.
  Reserve the `flow:` prefix for this integration.

## See also

- [Overview](overview.md)
- [Runtime Services](runtime.md)
- [Engine](engine.md)
- [Scheduling Integration](scheduling.md)
- [Event Overview](../event/overview.md)
