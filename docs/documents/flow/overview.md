# Flow

Schemata Flow models business processes as strongly-typed C# classes and runs them against a
persistent store. A `Schemata.Flow.Skeleton.Models.ProcessDefinition` subclass declares a BPMN
graph; an engine advances a token through it in response to external triggers. Every transition
is written as a `SchemataProcessTransition` row, the live process state lives on a
`SchemataProcess` row, and the running tokens live on `SchemataProcessToken` rows. The audit
trail is a byproduct of execution. The default engine `StateMachineEngine` runs a single-token
subset of the BPMN AST; the opt-in multi-token engine has its own [executable-subset matrix](bpmn-engine.md#feature-matrix). Richer engines plug in as keyed `IFlowRuntime` services.

Token and transition `Process` properties carry `[ResourceReference(typeof(SchemataProcess))]`
and persist the full canonical owner name. Runtime factories require the process canonical name
before creating either row. Resource names remain assigned by consumer repository advisors.
Process-scoped execution, read entitlement, call-activity completion, and cancellation compare
these full references directly.
`ResourceNameDescriptor` recognizes the typed reference whose target pattern matches the complete
structural parent. It composes child names from that canonical parent and binds URI parent
predicates to the same full value; ordinary unannotated parent fields retain leaf identifiers.

Definition navigation uses one Foundation query with optional ordinal name/version filters.
HTTP binds `definitionName`/`definitionVersion`; gRPC binds `definition_name`/`definition_version`.
Foundation contributors provide equivalent filtered definitions links and canonical process/token
associations for both transports. Transport resolvers suppress unpublished destinations.
Definition GET, catch, and parent/child process-operation links are not part of this surface.

## Where the code lives

| Package                      | Key files                                                                                                                                                                                                                                                                                                                      |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Schemata.Flow.Skeleton`     | `Models/` (AST: `ProcessDefinition.cs`, elements, requests), `Builders/` (DSL: `ProcessBuilder.cs`, `ActivityBehavior.cs`), `Runtime/` (`IFlowRuntime.cs`, `IFlowCatchHandler.cs`, contexts, registration), `Observers/` (`IFlowTransitionAdvisor.cs`, `IFlowSourceAdvisor.cs`), `Entities/` (process, token, source, transition rows)                 |
| `Schemata.Flow.Foundation`   | `Features/SchemataFlowFeature.cs`, `Builders/SchemataFlowBuilder.cs`, `Extensions/FlowBuilderExtensions.cs`, `IFlowRunner.cs`, `FlowRunner.cs`, `StartProcessOptions.cs`, `ProcessRegistry.cs`, `ProcessPersistence.cs`, `ProcessLifecycleNotifier.cs`, `Advisors/AdviceSourceProjection.cs` |
| `Schemata.Flow.StateMachine` | `StateMachineEngine.cs`, `StateMachineFlowEngineValidator.cs`, `StateMachineValidator.cs`, `Features/SchemataFlowStateMachineFeature.cs`, `Extensions/FlowStateMachineBuilderExtensions.cs`                                                                                                                                    |
| `Schemata.Flow.Bpmn`         | `BpmnEngine.cs`, `BpmnValidator.cs`, `BpmnFlowEngineValidator.cs`, `Features/SchemataFlowBpmnFeature.cs`, `Extensions/FlowBpmnBuilderExtensions.cs`, `Runtime/`                                                                                                                                                                |
| `Schemata.Flow.Event`        | `Features/SchemataFlowEventFeature.cs`, `Handlers/FlowEventCatchHandler.cs`, `Handlers/FlowEventHandler.cs` |
| `Schemata.Flow.Scheduling`   | `Features/SchemataFlowSchedulingFeature.cs`, `Handlers/FlowTimerCatchHandler.cs`, `Runtime/FlowTimerJob.cs` |
| `Schemata.Flow.Http`         | `Features/SchemataFlowHttpFeature.cs`, `Controllers/ProcessDefinitionsController.cs`                                                                                                                                                                                                                                           |
| `Schemata.Flow.Grpc`         | `Features/SchemataFlowGrpcFeature.cs`, `Services/ProcessDefinitionService.cs`                                                                                                                                                                                                                                                  |

## Package structure

| Package                      | Role                                                                                |
| ---------------------------- | ----------------------------------------------------------------------------------- |
| `Schemata.Flow.Skeleton`     | AST, entity types, builders, runtime and observer contracts                         |
| `Schemata.Flow.Foundation`   | `UseFlow` feature, registry, runner, persistence, lifecycle notifier                |
| `Schemata.Flow.StateMachine` | Default single-token engine and its validator; activated by `UseStateMachine()`     |
| `Schemata.Flow.Bpmn`         | Multi-token executable BPMN subset and validator; activated by `UseBpmn()` |
| `Schemata.Flow.Event`        | Bridges message/signal catches to the event bus                                     |
| `Schemata.Flow.Scheduling`   | Bridges timer catches to the scheduler                                              |
| `Schemata.Flow.Http`         | Process execution and read endpoints over HTTP                                      |
| `Schemata.Flow.Grpc`         | Process execution and read endpoints over gRPC                                      |

`Schemata.Flow.StateMachine` ships in its own package and is activated by `UseStateMachine()`.
The feature depends on `SchemataFlowFeature` and registers `StateMachineEngine` as a keyed
singleton `IFlowRuntime` under `FlowConstants.Engines.StateMachine` (the string
`"statemachine"`), plus `StateMachineFlowEngineValidator` as an enumerable
`IFlowEngineValidator`. `Schemata.Flow.Bpmn` is a separate opt-in package activated by
`UseBpmn()` and selected with `flow.Use<TProcess>(engine: "bpmn")`; see [BPMN Engine](bpmn-engine.md)
and [BPMN Inclusive Merge](bpmn-inclusive-merge.md).

## Startup

`UseFlow()` installs the foundation and returns a builder for process definitions and optional engines.
`UseStateMachine()` and `UseBpmn()` install runtimes under different keys. Neither changes a
definition's engine selection; `Use<T>()` without an engine selects `statemachine`.

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Flow.Bpmn.Extensions;
using Schemata.Flow.StateMachine.Extensions;

builder.UseSchemata(schema => {
    schema.UseFlow()
          .UseStateMachine()
          .UseBpmn()
          .Use<OrderProcess>()
          .Use<ComplexProcess>(engine: "bpmn");
});
```

`Use<TProcess>()` returns the builder, so definitions chain. An optional
`Action<ProcessConfiguration>` configures the individual definition without breaking the chain.

`SchemataFlowFeature.Priority` is `SchemataConstants.Orders.Extension + 70_000_000` =
`470_000_000`. Its `ConfigureServices` registers:

1. `IProcessRegistry` (`ProcessRegistry`, singleton). The factory eagerly registers every
   configuration through `RegisterAsync`, which validates the definition and resolves its keyed
   engine.
2. `ProcessPersistence` (singleton); `ProcessLifecycleNotifier` (scoped).
3. `FlowRunner` and `IFlowRunner` (scoped).
4. `IFlowSourceAdvisor<>` (scoped, enumerable) for source-bound advisors.
5. The core transition handlers: `CompleteActivityHandler`, `CorrelateMessageHandler`,
   `ThrowSignalHandler`, `TerminateProcessHandler`, and `CancelTokenHandler` (scoped). The HTTP and
   gRPC features add source loading and start handling through `FlowResourceRegistration`.

Each engine feature supplies its own keyed runtime and an engine-specific validator. The marker
dependency on `SchemataFlowFeature` does not supply an engine or choose the persisted entity types.

## Security

`SchemataFlowBuilder` implements `IResourceBuilder`. Configure transport authentication and authorization on that builder:

```csharp
schema.UseSecurity();
schema.UseFlow()
      .WithAuthentication("Bearer")
      .WithAuthorization()
      .MapHttp();
```

`WithAuthorization()` installs Flow-owned target admission, process/token/transition read entitlement,
and current-eligibility checks in the default mutation handlers. It activates only those Flow resources.
Register `IRepository<SchemataProcessParticipant>` using the same provider as the process repositories.

- Get/List permit the operation's global read permission or valid historical `Participation` rows.
  Participant predicates reach the database before pagination and counting.
- Start requires `start` permission. A successful user start records historical participation in its unit of work.
- Complete, correlate, signal delivery, and cancel require the action permission and valid `Eligibility`
  for the selected live token and its current activity. Historical participation alone grants no mutation.
- Terminate requires process-wide eligibility (no token/activity) or the explicit `administer` permission.
  Administration replaces eligibility, not the requested action permission.
- Revoked assignments and assignments at or past expiry cannot authorize access.
  Flow stages resource mutations in its joined unit of work.

`FlowParticipantManager.GrantAsync` and `RevokeAsync` require `administer`; applications use them to
maintain participation and task assignments. The association uses a repository-assigned Uid and canonical
process/token/subject references. `IFlowSubjectResolver` returns a canonical actor and verified group
references; its default uses authenticated `sub` and supplies no groups. Supply an application resolver
for external subject mapping or group membership. Successful actions record the resolved actor, not groups.

Caller-facing resource methods use these policies over HTTP, gRPC, and direct dispatch through
the Resource method envelope. Event and timer continuations carry no framework principal:
matched subscriptions, live tokens, and active schedule generations govern their eligibility.
Configure the host's authentication middleware and permission services for caller-facing requests.
Without Flow authorization activation, existing unsecured execution remains available.

`IFlowTransitionAdvisor` and `IFlowSourceAdvisor` receive the dispatch's `AdviceContext` as a parameter;
Flow handlers never construct one, and a direct entry supplies the context it owns. See [Security](../security.md).

## Feature priority table

| Feature                           | Activation           | Priority    |
| --------------------------------- | -------------------- | ----------- |
| `SchemataFlowFeature`             | `schema.UseFlow()`   | 470,000,000 |
| `SchemataFlowStateMachineFeature` | `.UseStateMachine()` | 470,100,000 |
| `SchemataFlowBpmnFeature`         | `.UseBpmn()`         | 470,200,000 |
| `SchemataFlowHttpFeature`         | `.MapHttp()`         | 470,300,000 |
| `SchemataFlowGrpcFeature`         | `.MapGrpc()`         | 470,400,000 |
| `SchemataFlowEventFeature`        | `.UseEvent()`        | 470,500,000 |
| `SchemataFlowSchedulingFeature`   | `.UseScheduling()`   | 470,600,000 |
| `SchemataFlowActorFeature`        | `.UseActor()`        | 470,700,000 |

Chain transport `Map*` calls and bridge or engine `Use*` calls from the builder returned by
`UseFlow()`.

## Architecture

```text
ProcessDefinition (C# class, DSL in constructor)
    |
    | validated by IFlowEngineValidator (StateMachineFlowEngineValidator)
    | held by      IProcessRegistry (ProcessRegistry, singleton)
    v
Flow request handlers
    |  resolve the keyed engine, arm catch handlers, persist, dispatch observers
    v
IFlowRuntime (StateMachineEngine, keyed singleton) -- computes the next ProcessSnapshot
    |
    | in unit of work: IFlowTransitionAdvisor (observes / rejects the transition)
    | in unit of work: IFlowCatchHandler.ArmAsync (provisions timers / subscriptions)
    | commit:      ProcessPersistence.PersistSnapshotAsync (single unit of work)
    | post-commit: IProcessLifecycleObserver
    v
persisted process row + token rows + transition row + source-binding rows
```

## Roles

- **`IProcessRegistry`** holds the compiled definitions, their `ProcessConfiguration`, and the
  type maps that correlate message and signal payloads to CLR types. Validation runs once, at
  registration.
- **`IFlowRunner<TProcess, TToken>`** is the programmatic facade. Its commands resolve handlers
  which load instances, invoke the engine, arm catches, persist the result, and notify observers.
- **`FlowRunner.RunEventAsync`** is a public bridge entry point that addresses a persisted token with
  an infrastructure trigger without an HTTP or gRPC request.
- **`IFlowRuntime`** is the engine contract. It reports the live catches in the process's fixed
  definition version. A trigger uses those matches to advance the selected token through its exact
  catch. The handler persists the resulting `ProcessSnapshot` under its own unit of work. See
  [engine matching](engine.md#findtriggertargetsasync) for custom runtime implementations.
- **`IProcessLifecycleObserver`** reacts to runtime events after persistence:
  `OnStartedAsync` / `OnTransitionedAsync` / `OnTerminatedAsync` / `OnFailedAsync`. Use transition
  advisors for token-level policy and catch handlers for delivery infrastructure.

## Internal command dispatch

`IFlowRunner` sends `ResourceMethodRequest<TProcess, TCommand, TResult>` envelopes (`TToken` on
`CancelTokenRequest`) through `IRequestDispatcher.SendAsync` using Flow's command records
(`StartProcessRequest`, `CompleteActivityRequest`, `CorrelateMessageRequest`, `RunEventRequest`,
`ThrowSignalRequest`, `TerminateProcessRequest`, `CancelTokenRequest`, all `ICommand<TResult>`).
The HTTP/gRPC custom-method adapters (`CompleteActivityHandler` and friends) forward mounted
resource-method requests via `IRequestExecutor.ExecuteAsync` into the same inner command handlers.
`RunEventRequest` is exposed through `IFlowRunner.RunEventAsync` and dispatched via
`FlowConstants.Contracts.RunEvent` without a Resource HTTP/gRPC custom-method route.

Infrastructure bridges use the local `IRequestExecutor` (and `DeliverSignalRequest` for fanned-out
signals) for internal commands:

- `Flow.Scheduling`'s `FlowTimerJob` calls `ExecuteAsync` with Scheduling's parent `AdviceContext`.
  `RunTimerRequest` validates the registration version, occurrence identity, and current timer
  catch inside the Flow transaction.
- `Flow.Event`'s `FlowEventHandler` groups matched dynamic projections (`Kind == "flow"`) by
  `(Target, Token, EventType)` and calls `StartAsync` in the restored message scope.
  `DeliverMatchedCatchRequest` validates the deduplicated set of active catch elements inside the
  Flow transaction before advancing.
- `DefaultThrowSignalHandler` fans out `DeliverSignalRequest` per matching process through
  `IRequestExecutor.StartAsync`, giving each target its own transaction and actor mailbox route.

When `Schemata.Flow.Actor` is enabled, `RunTimerRequest`, `DeliverMatchedCatchRequest`, and
`DeliverSignalRequest` route to the same per-process mailbox (`ActorId("flow", processCanonicalName)`)
alongside per-instance write commands. Without `Flow.Actor`, the local executor runs their keyed
handlers directly.

Because `FlowRunner` and callers invoking `IRequestDispatcher` or `IRequestExecutor` converge on
these command contracts, registered `IRequestPipelineAdvisor<TRequest, TResponse>` implementations run
around the corresponding command or `ResourceMethodRequest` pipeline stage. The Flow HTTP/gRPC
definition-listing endpoints dispatch `ListProcessDefinitionsQuery` through `IRequestDispatcher.SendAsync`.

## Extension points

- **Custom engine:** Register the [typed runtime and engine identity](engine.md#iflowruntime) under
  one key and pass it to `flow.Use<TProcess>(engine: "...")`.
- **Transition advisors** — Implement `IFlowTransitionAdvisor` (an `IAdvisor<FlowTransitionContext>`)
  and register via `TryAddEnumerable` to observe or reject a transition. The pipeline is ordered by
  `IAdvisor.Order` and runs inside the transition unit of work, before the commit; rejecting means
  throwing, since `Block` and `Handle` only end the chain.
- **Catch handlers** — Implement `IFlowCatchHandler` and register via `TryAddEnumerable`. `Handles`
  declares which catch kinds the handler delivers; `ArmAsync` runs inside the transition unit of work,
  before the commit, and provisions the infrastructure a new waiting state depends on. A throwing
  handler aborts the transition. Arming is required infrastructure, so it runs after the advisor
  pipeline and no advisor can suppress it.
- **Source-bound advisors** — Implement `IFlowSourceAdvisor<TSource>` (an
  `IAdvisor<FlowTransitionContext, TSource>`) for advisors that read the entity bound to the
  current process or token. The default `AdviceSourceProjection<TSource>` projects the token's
  business position onto the bound entity's declared members and writes it back in the same unit
  of work before the commit; see [Runtime Services](runtime.md) for the projection matrix.
- **Lifecycle observers** — Implement `IProcessLifecycleObserver` and register via
  `TryAddEnumerable` to react to `OnStartedAsync`, `OnTransitionedAsync`,
  `OnTerminatedAsync`, and `OnFailedAsync` after the commit.
- **Transport** — Chain `.MapHttp()` or `.MapGrpc()`.
- **Integrations** — Chain `.UseEvent()` to bridge message/signal catches to the event bus,
  and `.UseScheduling()` to bridge timer catches to the scheduler.
- **Custom condition evaluator** — Implement `IConditionExpression` and pass it to
  `ProcessBuilder.When(IConditionExpression)`.

## Design rationale

The definition (a C# class) is decoupled from the engine (a keyed service), so the execution
model can be swapped without rewriting business logic. Persistence is one unit of work per
transition, covering the process row, every live token, the new transition row, and the
source-binding rows; the audit history never diverges from the live state. The transition
advisor pipeline runs before the commit precisely so that a process never persists into a
waiting state whose wake-up infrastructure (a timer job, an event subscription) failed to be
created.

## Caveats

- The `IProcessRegistry` singleton factory registers the configured definitions on first resolution.
  Registration instantiates each
  `ProcessDefinition`, which runs its DSL constructor; keep those constructors cheap.
- `StateMachineEngine` runs a subset of the AST. The validator rejects unsupported elements
  (parallel / inclusive / complex gateways, sub-processes, multi-instance loops, non-interrupting
  boundary events) when the registry registers the definition.
- `SchemataProcess` implements `ISoftDelete`; the default query filter hides tombstoned
  instances. Read them with `QueryOptions(IgnoreSoftDelete: true)` on the query.
- `SchemataProcessToken.Bookkeeping` is an engine-private `Dictionary<string, int>` (loop
  counters, execution metadata) persisted as a JSON column through the provider dictionary
  conversion. Engines mutate it directly; application code must not.
- `Annotations` is application metadata. Engine bookkeeping belongs in `Bookkeeping`.

## See also

- [AST Reference](ast.md)
- [DSL Reference](dsl.md)
- [Engine](engine.md)
- [State Machine](state-machine.md)
- [Validator](validator.md)
- [BPMN Engine](bpmn-engine.md)
- [BPMN Inclusive Merge](bpmn-inclusive-merge.md)
- [Runtime Services](runtime.md)
