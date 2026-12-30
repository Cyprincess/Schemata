# Flow runtime services

Flow handlers load persisted state, drive the keyed engine, arm catches, and persist
the resulting snapshot. The registry publishes compiled definitions. `ProcessPersistence`
coordinates process, token, transition, source-binding, and compensation repositories under
one unit of work.

## Where the code lives

| Package                    | Key files                                                                                                                                                                                                                                                                                                                                                                                                                         |
| -------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Schemata.Flow.Foundation` | `FlowRunner.cs`, `IFlowRunner.cs`, `ProcessRegistry.cs`, `ProcessPersistence.cs`, `ProcessLifecycleNotifier.cs`, `Handlers/FlowHandlerSupport.cs`, `Advisors/AdviceSourceProjection.cs`, `StartProcessOptions.cs`                                                                                                                                                                                                                                                                               |
| `Schemata.Flow.Skeleton`   | `Runtime/IFlowRuntime.cs`, `Runtime/FlowRuntimeCapabilities.cs`, `Runtime/IProcessRegistry.cs`, `Runtime/IProcessLifecycleObserver.cs`, `Runtime/TokenStates.cs`, `Runtime/FlowSourceDescriptor.cs`, `Runtime/ProcessStates.cs`, `Models/FlowSourceProjection.cs`, `Builders/FlowSourceBindingBuilder.cs`, `Runtime/IFlowCatchHandler.cs`, `Observers/IFlowTransitionAdvisor.cs`, `Observers/IFlowSourceAdvisor.cs`, `Observers/FlowTransitionContext.cs`, `Entities/SchemataProcess.cs`, `Entities/SchemataProcessToken.cs`, `Entities/SchemataProcessSource.cs`, `Entities/SchemataProcessTransition.cs`, `Entities/SchemataProcessCompensation.cs` |

## ProcessRegistry

`ProcessRegistry` implements `IProcessRegistry` and is a singleton. Registrations are keyed by
case-insensitive definition name and ordinal version. Registry publication and latest selection are atomic.

Registering a configuration:

1. Instantiates the `ProcessDefinition` subclass, running its DSL constructor.
2. Resolves the keyed `IFlowRuntime` for the configuration's engine; a missing engine throws
   `InvalidOperationException`.
3. Calls `Validate` on every `IFlowEngineValidator` whose `EngineName` matches the configuration's
   engine. Both built-in validators reject inert AST (`AdHocSubProcess`, `LinkDefinition`,
   `MultipleDefinition`) rather than letting it execute with degraded semantics.
4. Compiles every string condition expression with the keyed `IExpressionCompiler` selected by the
   configuration's `Language`. A missing or unregistered language throws
   `FailedPreconditionException`; a malformed expression throws `InvalidArgumentException`.
5. Freezes and publishes the `ProcessRegistration`; a duplicate name/version throws `AlreadyExistsException`.

```csharp
ValueTask RegisterAsync<TProcess>(string? engine = null,
    Action<ProcessConfiguration>? configure = null, CancellationToken ct = default)
    where TProcess : ProcessDefinition;
ValueTask RegisterAsync(ProcessConfiguration configuration, CancellationToken ct = default);
ValueTask UnregisterAsync(string processName, string version, CancellationToken ct = default);
IReadOnlyCollection<ProcessRegistration> GetRegisteredProcesses();
bool IsRegistered(string processName, string version = "1");
ProcessRegistration? GetRegistration(string processName, string version = "1");
```

`ProcessConfiguration.Version` and `StartProcessOptions.DefinitionVersion` default to the exact version
`"1"`. Set `IsLatest` when registering a version to select it for new starts explicitly requesting
`DefinitionVersion = "latest"`. No lexical or numeric version ordering is inferred. Removing the selected
version clears latest selection instead of choosing a different graph.

Each new process persists the resolved name and exact `DefinitionVersion`. Resume, message, signal,
timer, and source projection paths resolve that binding. Missing or non-exact historical bindings fail
with `FailedPreconditionException` before transition writes. Applications retain the original definitions
needed by live instances and handle pre-version persisted data themselves. Call activities select their
child definition with `CallActivity.DefinitionVersion`; child rows retain the resolved version.

Definition listings return each version at `definitions/{definition}/versions/{version}`.

Publication freezes framework-owned graph topology, node settings, and condition/task delegate slots.
Changing a published graph throws; labels and application-owned state captured by delegates remain
application responsibilities. A removed version key cannot be reused within the registry lifetime.

## Task execution

`ProcedureTaskBase` executes on both engines. The engine creates a `FlowTaskContext` for the actual
addressed token, awaits `InvokeAsync(context, ct)`, and resolves the outgoing auto-flow. When no flow
resolves, the token parks at the procedure name. Spawned branches execute against their newly created
child token; parent annotations are independent.

`ScriptTask<TInput, TResult>` resolves its keyed compiler at operation use. `BusinessRuleTask<TInput,
TResult>` resolves its application handler by `(Key, Version)`. The registry retains structural engine
validation and compilation of string conditions; task language, handler, and binding errors surface
when the task runs. Runtime capability flags describe engines and are not a registry service directory.

Input and output delegates receive the same operation cancellation token and Flow-owned unit of work.
`SourceAsync` tracks loaded sources so later tasks and source conditions observe the current object.
Output delegates may update that object for the Flow source flush or stage an explicit mutation using
`context.UnitOfWork`. Flow persistence commits the operation; engines and bindings do not commit it.
Task failure aborts process, token, source, and transition persistence together.

Field-table output validates all fields and conversions before changing annotations. Compiler options
capture read-only function entries at publication; mutable application closure state remains outside
that snapshot. Exact process versions retain their typed binding and handler version. See
`Models/ScriptTask.cs`, `Models/BusinessRuleTask.cs`, `Runtime/FlowTaskContext.cs`,
`ProcessRegistry.cs`, and `ProcessPersistence.cs` for these execution boundaries.


## FlowRunner

`FlowRunner<TProcess, TToken>` is a scoped facade for types selected by the host. Inject
`IFlowRunner<TProcess, TToken>` for programmatic starts, completions, correlation, signals,
termination and cancellation. The two convenience start overloads carry no principal; the
caller-aware overloads accept a nullable `ClaimsPrincipal`. HTTP and gRPC adapters use the
Resource method envelope, then forward to the same Flow command handlers. Bridges dispatch
their commands directly in a fresh scope, without creating a framework principal.

| Method             | Behavior                                                                                                                                                                                |
| ------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `StartAsync`       | Adds a `SchemataProcess` through the repository before binding sources or calling `engine.StartAsync`, runs advisors, persists the snapshot, and returns the process row. |
| `CompleteAsync`    | Loads tokens, calls `engine.AdvanceAsync`, runs advisors, persists, and returns the snapshot.                                                                                           |
| `CorrelateAsync`   | Finds live catches for the message name on the supplied token or across the process if omitted. Requires one match, passes it to the engine, runs advisors, persists, and returns the snapshot. |
| `RunEventAsync` | Fires the selected catch on one live token. An addressed signal can fire multiple matching branches of the same BPMN parallel event-based gateway in one turn. |
| `ThrowSignalAsync` | Finds candidate processes with waiting tokens or active hosts, including inline catches, boundaries and event-subprocess starts. The engine checks live catch eligibility in each candidate's own scope and unit of work, bounded by `SchemataFlowOptions.SignalBroadcastConcurrency`. Returns one `SignalDeliveryResult` per candidate, ordered by canonical name; a failing target rolls back only itself and the broadcast continues. |
| `TerminateAsync`   | Marks every live token `Cancelled`, sets the process state to `Terminated`, runs advisors, persists, and notifies observers.                                                            |
| `CancelTokenAsync` | Cancels one token, sets the process state to `Cancelled` only when every token is terminal, runs advisors, and persists.                                                                |

`StartProcessOptions` carries `DefinitionVersion`, `DisplayName`, `Description`, and `IdempotencyKey`.
The display fields are copied onto the process row at start. The idempotency check finds a live row
with the same definition name and key in the enclosing serializable unit of work; the lookup
index is not unique. The `StartAsync<TState>` overload
binds the source row to the process through
`SchemataProcessSource`, so source advisors can find and update it during later transitions.

### Per-transition core

Every state-changing method follows the same pattern:

1. Load persisted tokens for the addressed process.
2. Snapshot previous waiting positions for advisor comparisons (`WaitingMap(tokens)`).
3. Create `FlowExecutionContext` with the shared `IUnitOfWork`, the execution scope's
   `IServiceProvider`, and the initiating principal. Timer and event bridges set the principal to
   `null` for system-initiated continuations.
4. Invoke the engine driver to compute a `ProcessSnapshot`.
5. For each distinct token in the snapshot, build a `FlowTransitionContext` and run the
   `IFlowSourceAdvisor<TSource>` pipeline for every binding row in that token's scope, then flush
   the entities task code touched through `FlowTaskContext.SourceAsync` / `BindSourceAsync`. The
   projection and write-back semantics are described in the source advisors section below.
6. For each transition in the snapshot, build a `FlowTransitionContext`, run the
   `IFlowTransitionAdvisor` pipeline against it, then run `IFlowCatchHandler.ArmAsync`. Both run
   inside the transition unit of work, before the commit: an advisor or handler that throws aborts
   the transition before anything is persisted. Arming is not conditional on the pipeline result —
   an advisor that returns `Block` ends the advisor chain only.
7. Persist the snapshot through `ProcessPersistence.PersistSnapshotAsync`. `PersistSnapshotAsync`
   upserts the process and token rows and appends transition rows; source-binding rows are written
   separately via `BindStartSourceAsync` (start path) and via the source advisor (transition path).
   All five repositories are joined to one unit of work inside `ProcessPersistence.ExecuteAsync`, so
   the writes commit or roll back together.

For local, RabbitMQ, and matched subscription delivery, the receiver selects a live catch in the
process's pinned definition before binding the payload. The selected message or signal declaration
supplies its `PayloadType`, including when it is inline or nested. The same event name can use
different payload types across versions or catches. Raw JSON and literal strings retain their
distinct meanings. A literal string or typed object must be compatible with the selected declaration.

A signal broadcast resolves each candidate against that candidate's definition. For broadcast and
matched subscription delivery, Flow binds the payload for all selected catches of a process before
executing any of them. If one token advances, the same delivery can reach only originally selected
catches that are still live; catches exposed by that advancement wait for a later delivery.
The ordered broadcast reply records a separate status and definition identity for each process.
A failed target retains the projected public domain error when available; unexpected failures
expose a generic error. A failure does not replace the results of other processes.

After persistence commits, `ProcessLifecycleNotifier` publishes the lifecycle notifications
described below. An addressed operation reports refusal of its own catch through
`FlowTriggerConditionNotMetException`, including on a RabbitMQ reply. A refusal propagated by a
nested operation is an execution failure of the enclosing operation and notifies its failure observers.

`UpdatedBy` is resolved from the `ClaimsPrincipal`: the subject claim becomes `users/{sub}`, falling
back to `Identity.Name`.

## SchemataProcess entity

```csharp
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

[Table("SchemataProcesses")]
[CanonicalName("processes/{process}")]
[PrimaryKey(nameof(Uid))]
[Index(nameof(DefinitionName), nameof(IdempotencyKey))]
public class SchemataProcess : IIdentifier, ICanonicalName, IConcurrency, IDescriptive,
                                ISoftDelete, ITimestamp, IStateful, IAnnotatable
{
    public virtual string  DefinitionName { get; set; }  // registered definition name
    public virtual string  DefinitionVersion { get; set; } // exact registered version
    public virtual string? IdempotencyKey { get; set; }  // start idempotency key; released on terminal state
    public virtual string? DisplayName    { get; set; }  // optional human-readable label
    public virtual string? Description    { get; set; }  // optional description
    public virtual string? State          { get; set; }  // Running / Waiting / Completed / Failed / Terminated / Cancelled
    public virtual Dictionary<string, string?> Annotations { get; set; }  // application metadata
}
```

It implements `ISoftDelete`, so the default query filter hides tombstoned instances; read them with
`QueryOptions(IgnoreSoftDelete: true)` on the query. `IConcurrency` carries the optimistic
`Timestamp`. The aggregate state on `SchemataProcess.State` is computed by
`TokenAggregator.ApplyAndAggregate`; per-token state lives on `SchemataProcessToken.StateName`,
`SchemataProcessToken.WaitingAtName`, and `SchemataProcessToken.State`. The start transaction
looks up live keys through the ordinary `(DefinitionName, IdempotencyKey)` index. A matching live
key returns `AlreadyExistsException`. When the process reaches a terminal state the key moves into
`Annotations["schemata/flow/idempotency-key"]` so the same key can start again.

## SchemataProcessToken entity

```csharp
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

[Table("SchemataProcessTokens")]
[CanonicalName("processes/{process}/tokens/{token}")]
[PrimaryKey(nameof(Uid))]
public class SchemataProcessToken : IIdentifier, ICanonicalName, IConcurrency, IStateful,
                                     ITimestamp, ISoftDelete, IAnnotatable
{
    public virtual string  Process     { get; set; }  // owning process leaf id
    public virtual string? Spawner     { get; set; }  // canonical name of the spawning token
    public virtual string  ScopeName     { get; set; }  // empty at root, sub-process element name below
    public virtual string  StateName     { get; set; }  // current element name
    public virtual string? WaitingAtName { get; set; }  // waiting element name
    public virtual Dictionary<string, int>    Bookkeeping { get; set; }  // engine-private counters
    public virtual Dictionary<string, string?> Annotations { get; set; }  // application metadata
    public virtual string? State       { get; set; }  // Active / Waiting / Completed / Failed / Cancelled / Compensating / Compensated
}
```

`Bookkeeping` is engine-owned and persisted as a JSON column through the provider dictionary
conversion; `Annotations` is client-owned and engines never write it. Application payloads and
source rows are represented through `SchemataProcessSource` bindings and source advisors. The set
of live states (`Active`, `Waiting`) and join-counted states (`Waiting`, `Failed`) live in
`Runtime/TokenStates.cs`.

`ScopeName` identifies the structural graph scope; the root uses an empty string. BPMN resolves
the scope activation through the `Spawner` canonical-name chain. Joins and inclusive upstream
checks compare that activation, and termination/cancellation captures its descendants before
changing token states. Completed child scopes resume waiting ancestors through the same engine
completion pass, including catch, event-gateway, call and compensation completion routes.

Each call-activity entry consumes its arriving token and creates a fresh same-scope waiting
token. The parent Spawn transition references that waiter's canonical name and the called
process canonical name, so a previous terminal child cannot complete a later call activation.
These paths are owned by `Schemata.Flow.Bpmn/BpmnEngine.cs`, `Runtime/SubProcesses/CallActivityExecutor.cs`
and `Schemata.Flow.Skeleton/Utilities/ProcessScopeMap.cs`.

Standard loops initialize the activity's `loopCounter` at entry and evaluate each test-before
decision once. Activity guards receive the trigger payload used by their procedure body;
explicit defaults are selected after guarded alternatives. Compensation registration happens
at activity completion before outgoing routing. Transaction compensation selects its error
or cancel continuation after the compensation outcome is known.

## SchemataProcessTransition entity

```csharp
using System.ComponentModel.DataAnnotations.Schema;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;

[Table("SchemataProcessTransitions")]
[CanonicalName("processes/{process}/transitions/{transition}")]
[PrimaryKey(nameof(Uid))]
public class SchemataProcessTransition : IIdentifier, ICanonicalName, IConcurrency, ITimestamp
{
    [ResourceReference(typeof(SchemataProcess))]
    public virtual string? Process   { get; set; }  // owning process canonical name

    [ResourceReference(typeof(SchemataProcessToken))]
    public virtual string? Token     { get; set; }  // token canonical name
    public virtual TransitionKind Kind { get; set; }  // Move / Cancel / Fail / Fork / Join / Spawn / Compensate
    public virtual string? Previous  { get; set; }  // state before
    public virtual string? Posterior { get; set; }  // state after
    public virtual string Event      { get; set; }  // trigger name
    public virtual string? Note      { get; set; }
    public virtual string? UpdatedBy { get; set; }
}
```

One transition row is written per state change, in the same unit of work as the instance update.
The state-machine engine emits `Move`, `Cancel`, and `Fail`; the BPMN engine additionally emits
`Fork`, `Join`, `Spawn`, and `Compensate`.

## Persistence

`ProcessPersistence.ExecuteAsync` opens a unit of work over `IRepository<SchemataProcess>`, joins
the token, transition, source-binding, and compensation repositories into the same unit of work, executes the
supplied runtime work, and commits. `PersistSnapshotAsync` upserts the process and token rows and
appends transition rows by staging each entity through `IResourceMutation<TEntity>` on that shared
unit of work, so `IResourceMutationCommittedAdvisor<TEntity>` callbacks fire after the commit.
Source-binding rows are written through `BindStartSourceAsync` on the
start path and through `FlowTaskContext.BindSourceAsync` for token-scoped rows; their concurrency
stamps are refreshed by the source advisor pipeline on every transition. All five repositories commit or
roll back together because they share the same unit of work. `ProcessPersistence` owns durability in
the runtime commit path, and lifecycle observers are post-commit notifications.
Loaded tokens are indexed by process within the operation's `FlowPersistenceScope`; persistence
reuses that index instead of querying each canonical name. Without a prior load, it performs one
process-scoped token load. Newly staged tokens keep their create-path authority and concurrency stamps.

### Resource names and engine creation callbacks

The application supplies `Name` for persisted runtime resources through an
`IRepositoryAddAdvisor<TEntity>` registered with `TryAddEnumerable`. Run the naming advisor before
`AdviceAddCanonicalName.DefaultOrder` (120,000,000), preserve an explicitly supplied `Name`, and
cover processes, tokens, transitions, compensation rows, and event subscriptions when that bridge
is enabled. Canonical-name derivation and validation remain in the repository pipeline; the
framework provides no generated-name fallback.

`DefaultStartProcessHandler` awaits repository creation of the process before source bindings or
engine execution use its identity. Token factories return unnamed objects; engines await
`FlowExecutionContext.CreateTokenAsync` before using a token's canonical name in transitions,
spawner links, or called-process work. Repository creation stages the row and runs its add advisors;
the surrounding unit of work still owns the commit.

Custom engines and callers constructing `FlowExecutionContext` must initialize its three required
callbacks: `CreateProcessAsync`, `CreateTokenAsync`, and `PersistSnapshotAsync`. The first two add
rows through the joined repositories. The third persists a called process's snapshot within that
same unit of work. Forward these callbacks into child contexts and await them at the same identity
boundaries; an in-memory naming substitute bypasses the consumer's repository policy.

BPMN graph node and graph-reference names remain engine/model identifiers and may retain internal
generation. Persisted process, token, transition, compensation, and subscription resources are not
graph nodes. Source-binding `Name` values remain the supplied binding labels used to match
declarations within a process/token scope. Event subscriptions similarly retain `SubscriptionId`
as their lookup identity, separate from resource `Name`.

Flow timer jobs use `SchemataJob.Key` for their schedule slot. The timer bridge finds that row by
`Key` and passes its stored `CanonicalName` to unscheduling, rather than constructing a job URI.
Applications using the bridge also need naming advisors for scheduler jobs and executions.

Implementation: `src/Schemata.Flow.Foundation/FlowPersistenceScope.cs`,
`src/Schemata.Flow.Foundation/Handlers/DefaultStartProcessHandler.cs`,
`src/Schemata.Flow.Skeleton/Runtime/FlowExecutionContext.cs`,
`src/Schemata.Flow.Skeleton/Runtime/TokenFactory.cs`,
`src/Schemata.Flow.Bpmn/Runtime/SubProcesses/CallActivityExecutor.cs`,
`src/Schemata.Flow.Event/Handlers/FlowEventCatchHandler.cs`, and
`src/Schemata.Flow.Scheduling/Handlers/FlowTimerCatchHandler.cs`.

### Persisted compensation bindings

`ProcessSnapshot.CompensationBindings` carries scope owner, activity, and registration order.
Persistence reconciles that multiset within the process: unchanged rows retain `Uid`, `Name`, and
canonical name without writes; additions use consumer naming advisors and removals are deleted.
Terminal processes and empty snapshots clear bindings in the same joined transaction.
Reload supplies the durable
bindings through `FlowExecutionContext.LoadedCompensationBindings`; missing handlers fail explicitly.

### External effect recording and unknown-outcome boundaries

`FlowTaskInvocation` derives a deterministic `RequestId` from the token canonical name and persisted
`Bookkeeping` sequence counter and forwards it on `FlowTaskContext.RequestId` whether or not an
`IFlowEffectRecorder` is installed. When `RepositoryFlowEffectRecorder<TEffectIntent>` is registered,
its repository must allow independent writes while the outer Flow unit of work is open. The recorder
uses a separate repository scope and independently committed transactions, not savepoints of the
Flow transaction. On SQLite, put the effect ledger in a separate database file if Flow and the
ledger must write concurrently; another connection to the same file still shares its single-writer
limit.

- **Pre-execution claim (`Recorded`):** `RecordIntentAsync` commits a unique durable claim in an
  independent serializable transaction before the task body runs. A previously `Completed` claim
  skips the body; a previously `Recorded` or `OutcomeUnknown` claim throws
  `FlowEffectOutcomeUnknownException` without invoking the body again.
- **Required completion (`Completed`):** After the task body returns normally, `RecordCompletionAsync`
  writes `Completed` independently before the outer Flow transition commits.
- **Post-disposal unknown settlement (`OutcomeUnknown`):** When the task body throws
  `FlowEffectOutcomeUnknownException`, `FlowTaskInvocation` records the `RequestId` in
  `FlowPersistenceScope.EffectWrites` (`FlowEffectWriteSet`, shared with called subprocesses running
  in the same unit of work) and rethrows unchanged. `ProcessPersistence.ExecuteAsync` rolls back
  explicitly only for join or work failures prior to `CommitAsync`, never after `CommitAsync` has
  been entered, disposes the unit of work, and then settles each recorded `OutcomeUnknown` request
  identifier in occurrence order using a cleanup token unaffected by cancellation of the original
  request. A single error retains its original type and stack trace; multiple primary, rollback,
  disposal, and settlement errors surface together in occurrence order via `AggregateException`.
  Failure notifications in `FlowHandlerSupport` do not mask those errors. Direct engine invocations
  without an enclosing persistence scope settle `OutcomeUnknown` immediately in the current call.

Effect recording provides durable pre-execution claiming, replay fencing, and explicit unknown-outcome
visibility; it does not scan and resend effects and does not promise externally observable
exactly-once execution when a remote receiver or crash leaves an outcome indeterminate.

## Source advisors

`SchemataProcessSource` rows bind a process, or an individual token, to an application source
entity. A row with `Token = null` is a process-level binding; a row naming a token scopes the
binding to that branch. Flow matches each binding by `(Process, Token, Name)` within its unit of
work. `UseFlow()` registers the default source advisor
`AdviceSourceProjection<TSource>` as a scoped `IFlowSourceAdvisor<TSource>` through
`TryAddEnumerable` in `SchemataFlowFeature`; it runs with `Order = 0`, and additional
`IFlowSourceAdvisor<TSource>` implementations stack alongside it. `FlowRunner` drives the pipeline
once per distinct token per snapshot: projection is a function of state, not of individual
transition events.

`FlowTaskContext.SourceAsync` checks the current token, then its ancestors, then the process.
It resolves ancestors through `FlowExecutionContext.FindTokenAsync` and stops at a different
process. Following a spawner without that lookup fails with `FAILED_PRECONDITION`.

### Declaring source bindings

Declare bindings in the `ProcessDefinition` constructor with `BindSource<T>`:

```csharp
using Schemata.Abstractions.Entities;
using Schemata.Flow.Skeleton.Models;

public sealed class Order : ICanonicalName, IStateful
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? State         { get; set; }
    public string? PaymentState  { get; set; }
    public string? PaymentPhase  { get; set; }
}

public sealed class OrderProcess : ProcessDefinition
{
    public OrderProcess() {
        BindSource<Order>();                 // convention-named "order"; State slot -> IStateful.State
        BindSource<Order>("payment", b => b
            .State(o => o.PaymentState)
            .Lifecycle(o => o.PaymentPhase)
            .Projection(FlowSourceProjection.Auto));
    }
}
```

The binding name defaults to `FlowSourceDescriptor.DefaultBindingName`, which underscores and lowers
the type name (`Order` becomes `order`). The builders, `ProcessDefinition.BindSource`,
`FlowTaskContext` and `FlowRunner` all derive it there.
Overloads cover the convention form, a bare state member selector (`BindSource<Order>(o =>
o.State)`), and the builder form above. A `When<T>` guard condition also registers a default
declaration under the same convention name, with no member configuration; an explicit `BindSource`
declaration with that name replaces the default. One entity type can carry several named bindings:
on a multi-token engine, task code binds each branch to its own row with
`FlowTaskContext.BindSourceAsync(name, entity)`, and each row follows its own token's scope.

Registration compiles every declaration into a `FlowSourceDescriptor` with cached member accessors
(no runtime reflection during projection) and rejects invalid declarations: a duplicated binding
name raises `PROCESS_SOURCE_BINDING_DUPLICATE`, two declarations that target the same member of
one entity type raise `PROCESS_SOURCE_MEMBER_CONFLICT`, and a selector that is not a writable
instance `string?` property raises `PROCESS_SOURCE_MEMBER_INVALID`. Calling `BindSourceAsync` with
an undeclared name is legal and produces a data-only binding row: it takes part in write-back and
the stamp protocol but receives no projection.

### Two slots per binding

| Slot          | Receives                                                                                          | Default member                                                                     |
| ------------- | ------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------- |
| **State**     | The business position, per the projection matrix below                                             | `IStateful.State` when the entity implements it; otherwise the `.State(...)` member |
| **Lifecycle** | The binding scope's lifecycle: `Process.State` on process-level rows, the token status on token-level rows | Disabled until `.Lifecycle(...)` names a member                              |

### Projection modes

`FlowSourceProjection` controls what the State slot receives. The Lifecycle slot is independent:
on any mode other than `None`, a declared lifecycle member mirrors the scope lifecycle on every
projection pass.

| Mode            | State slot behavior                                                                                                                                          |
| --------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Auto` (default) | The business node name while the binding's scope is live; on a process-level binding, the process lifecycle state (`Completed`, `Failed`, `Terminated`, `Cancelled`) once the process is terminal. |
| `BusinessState` | The business node name while the scope is live. Terminal lifecycle is never written, so the last business value survives process completion.                    |
| `Terminal`      | The business node name while the scope is live (identical to `BusinessState`); on a process-level binding, the terminal process state once the process terminates. |
| `Lifecycle`     | The scope lifecycle on every pass (`Process.State` or the token status), in place of a node name.                                                            |
| `None`          | Nothing, on either slot. Write-back and the stamp protocol still run.                                                                                         |

"Live" has a precise meaning per scope. A token-level row projects while its token's status is
`Active` or `Waiting`; a terminal token stops projecting, which freezes a completed branch's value
(a later join does not overwrite a final business value such as `Captured`, and cancel/fail
visibility belongs to the Lifecycle slot). A process-level row projects while the process is
non-terminal and exactly one token is live. With more than one live token the binding cannot pick
a single business state, so it does not project and the advisor logs one warning per process and
binding recommending token-level bindings or an explicit mode.

Only business activity nodes project. The advisor classifies the token's current element by AST
type (`Activity` and not `ProcedureTaskBase`), never by name, so the synthetic names the DSL
generates (`Await_*` event-based gateways, `End_*` / `Enter_*` / `Catch_*` events, `Decision_*`
gateways) never reach the source row; the State slot keeps its previous value through those hops.
`SubProcess` and `CallActivity` are activities and project their own name while a token rests on
the host node. Writes are idempotent: the advisor compares the projected value against the current
member and skips the update when nothing changed.

### Concurrency-stamp protocol

Each binding row's `SourceTimestamp` records the bound entity's `IConcurrency.Timestamp`.
`FlowHandlerSupport.BindStartSourceAsync` reads the source through a fresh repository joined to the
outer unit of work and checks a supplied start stamp before staging the binding. Callers passing a
loaded source to `StartAsync` must supply its current stamp; a stale source aborts the start with
`FailedPreconditionException`, reason `FLOW_SOURCE_MODIFIED_CONCURRENTLY`. Sources without
`IConcurrency` retain their unstamped binding behavior.

`FlowTaskContext` captures the initial source stamp before returning the source to a task or staging
a token binding. Foundation supplies `FlowExecutionContext.ValidateSourceAsync` to check persisted
binding expectations before task mutation or source projection. The initial stamp remains fixed
through the operation's own writes, while provider optimistic concurrency uses the current entity
stamp for each write. Called processes share that initial authority and the persistence owner's
applied bindings. A successfully validated create or rebind may therefore retain an intermediate
own-write stamp until the final flush.
Applied binding refreshes retain their exact process/token/name/Uid authority in the shared persistence
scope, allowing successive signal targets to observe the operation's own rotated stamp. Initial external
binding validation and native source compare-and-swap remain active.

`FlowEventCatchHandler` resolves its subscription source, read repository, and mutation from the
active `FlowExecutionContext.Services` only when a transition enters or leaves a message or signal
catch, joining that operation's explicit unit of work. One scoped public runner can therefore arm
subscriptions across sequential completed operations. Flow.Event lifecycle publication requires the
installed Event producer; an in-process host selects
`schema.UseEvent().UseProducer(producer => producer.UseInProcess())` and opts its consumer scope
into `MatchDynamic(FlowConstants.EventSubscriptions.Kind)`. See [Flow event integration](event.md) for
subscription veto and wait outcomes. Trigger probes locate live catches without running guards. Both
engines evaluate the selected catch and its immediate exclusive decisions with the bound payload
before running tasks. Direct signal broadcast and matched event delivery report `ConditionNotMet`
when those guards refuse and no token advances. The same wait and subscriptions remain active, and
other recipients can still advance. A stale subscription reports `NoLongerWaiting`; invalid payloads
and execution errors report `Failed` and preserve failure handling. A timer occurrence whose guard
refuses settles without recording a Flow transition or rearming the wait.

The final stamp exists at the provider's write boundary: LinqToDB refreshes it when the statement
executes, and EF Core rotates it at unit-of-work commit. Save preparations project that final stamp
onto the process's binding rows and same-source bindings staged by called processes in the same
outer operation. Entity and binding writes commit or roll back together. A stale persisted binding
aborts the operation with `FLOW_SOURCE_MODIFIED_CONCURRENTLY`, surfaced as HTTP 412.

Sharing one source entity across two processes trips the same check: after one process writes the
entity, the other process's rows are stale, and its next transition fails with 412. That outcome
is intended; bind per-process entities or coordinate access in application code.

### Write-back

Entities a task loads or binds through `FlowTaskContext.SourceAsync<T>()` or
`BindSourceAsync<T>()` are tracked by identity `(type, canonical name)` and persisted
inside the transition's unit of work. Tasks may change the tracked entity for automatic write-back
or stage explicit `IResourceMutation<T>` updates with `context.UnitOfWork`. The final source flush
includes task mutations and source projection; explicit task writes remain part of the same outer
transaction. Projection reuses the tracked instance and observes the task's current fields.
Condition evaluation performs pure reads without source tracking or write-back; application code
must keep `When<T>` predicates free of source mutations.
Source advisors receive the execution through `FlowTransitionContext.Execution` and stage changes
there. `FlowHandlerSupport` owns binding-expectation validation and final entity/binding stamp flush;
native repositories retain optimistic concurrency for every source write.

Transition-time source reads pass `QueryOptions(IgnoreOwner: true, IgnoreSoftDelete: true)`, so a
process that was started earlier retains access to its already-bound source after ownership or
soft-delete state changes. The durable binding authorizes that transition; the override applies
only to the guarded repository call, and the start read keeps the owner filter while ignoring
soft-delete.

Projected values are part of the application's data contract. Consumers read business node names
and lifecycle states from the source row, so renaming a flow node changes what those consumers
observe. Treat node names as stable identifiers once a process runs in production.


## IFlowTransitionAdvisor

```csharp
using System.Security.Claims;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Models;

public interface IFlowTransitionAdvisor : IAdvisor<FlowTransitionContext>
{
}
```

A transition advisor is an `IAdvisor<FlowTransitionContext>`: the pipeline is ordered by
`IAdvisor.Order` and runs inside the transition unit of work, before the commit. Use it for work that
observes or rejects a transition — auditing, read-model projection, invariant enforcement.

Rejecting a transition is done by throwing, which aborts before persistence and rolls back everything
that joined the unit of work; external writes that already completed remain. Returning
`AdviseResult.Block` or `AdviseResult.Handle` only ends the advisor chain, because the engine has
already produced the snapshot by the time advisors run. Neither result suppresses catch arming.

The `PreviousWaitingAtName` field is the only source for the pre-transition waiting element, because
the snapshot already reflects the engine result by the time the advisor runs. `Principal` carries the
initiating caller and is `null` for timer and event continuations.

## IFlowCatchHandler

```csharp
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;

public enum FlowCatchKind { Message, Signal, Timer }

public interface IFlowCatchHandler
{
    bool Handles(FlowCatchKind kind);

    ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default);
}

public class FlowTransitionContext
{
    public ProcessDefinition? Definition          { get; set; }
    public required ProcessSnapshot Snapshot      { get; set; }
    public FlowExecutionContext Execution         { get; set; } = null!;
    public required TokenSnapshot Token           { get; init; }
    public string?            PreviousWaitingAtName { get; set; }
    public IUnitOfWork?       UnitOfWork          { get; set; }
    public ClaimsPrincipal?   Principal           { get; init; }
}
```

A catch handler owns whatever arrangement outside the engine its kind needs. `ArmAsync` runs for every
transition inside the transition unit of work, before the commit: it arms the catches the token now
waits on and releases the ones it just left. A throwing handler aborts the transition, so a process
never persists into a state whose timer job or event subscription was never created. The
`PreviousWaitingAtName` field is the only source for the pre-transition waiting element, because the
snapshot already reflects the engine result by the time the handler runs. `Principal` carries the
initiating caller and is `null` for timer and event continuations.

Arming is infrastructure. It runs after the advisor chain and an advisor's `Handle` or `Block`
result cannot skip it. A thrown exception still aborts the transition. Implement a catch handler
only for infrastructure you actually deliver; returning `true` from `Handles` tells the runtime
that delivery is available.

`Handles` answers a second question: before a token may park on a Message, Signal or Timer catch,
`FlowHandlerSupport.EnsureCatchesHaveHandlers` requires some registered handler to claim that kind, otherwise
the run fails rather than entering that wait. The diagnostic identifies the catch and its kind.
`Handles` is the availability check, not a per-transition filter: the runner invokes every
registered handler's `ArmAsync` and each handler decides whether it has anything to reconcile.

`Schemata.Flow.Event` registers `FlowEventCatchHandler` to maintain
`IRepository<SchemataEventSubscription>` rows; `Schemata.Flow.Scheduling` registers
`FlowTimerCatchHandler` to schedule and cancel timer jobs. Both register through
`TryAddEnumerable`, so additional handlers stack alongside. Subscriptions are token-scoped: arming
walks the full element tree, so nested message catches and boundary events on nested hosts each get a
row whose `Token` column names the armed token, while signals keep a process-wide row
(`Token = null`) and broadcast. Correlation therefore routes a bus event to exactly the waiting
token, and two tokens parked on the same message name correlate independently.

## IProcessLifecycleObserver

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Entities;

public interface IProcessLifecycleObserver
{
    Task OnStartedAsync(SchemataProcess process, CancellationToken ct = default)
        => Task.CompletedTask;

    Task OnTransitionedAsync(
        SchemataProcess process, SchemataProcessTransition transition,
        CancellationToken ct = default)
        => Task.CompletedTask;

    Task OnTerminatedAsync(SchemataProcess process, CancellationToken ct = default)
        => Task.CompletedTask;

    Task OnFailedAsync(SchemataProcess process, Exception exception, CancellationToken ct = default)
        => Task.CompletedTask;
}
```

Each method provides a no-op default body so implementations override only the hooks they care
about. The runtime fires the observers after `ProcessPersistence` commits. Each observer call is
wrapped in its own try/catch; thrown observers are logged at warning and never affect the committed
transition. `Schemata.Flow.Event` registers `ProcessEventLifecycleObserver`, which publishes the
process events (`ProcessStartedEvent`, `TransitionMadeEvent`, `ProcessCompletedEvent`,
`ProcessFailedEvent`) on the event bus. It is the only lifecycle observer interface — the per-token
observer path and its fork/join/cancel events were removed, so lifecycle reactions belong here or in
a transition advisor.

## Extension points

- Implement `IFlowTransitionAdvisor` and register via `TryAddEnumerable` to observe or reject a
  transition before it commits.
- Implement `IFlowCatchHandler` and register via `TryAddEnumerable` to own the delivery of a catch
  kind and provision the infrastructure it depends on.
- Implement `IProcessLifecycleObserver` and register via `TryAddEnumerable` to react after the
  commit.
- Implement `IFlowSourceAdvisor<TSource>` and register it via `TryAddEnumerable` to project runtime
  state onto bound source entities in the transition unit of work.
- Call `IProcessRegistry.RegisterAsync` to add a definition after startup.

## Design rationale

`FlowRunner` takes a `ClaimsPrincipal?` rather than reading `HttpContext`, so the foundation layer
stays free of the transport. The HTTP and gRPC surfaces project their own request into a principal
before calling in.

## Caveats

- `ProcessRegistry` is materialized synchronously during singleton construction, which runs each
  `ProcessDefinition` constructor. Keep those constructors cheap.
- `ThrowSignalAsync` scans persisted tokens with `WaitingAtName != null` or state `Active` to find
  signal candidates. For large deployments, index the token fields used by that scan.
- A broadcast has no cross-target atomicity and no built-in retry: each target commits on its own, so
  a partially delivered broadcast is a normal outcome. Read the returned results and decide there
  whether to redeliver. On a single-writer store such as SQLite, set `SignalBroadcastConcurrency` to
  1 — concurrent deliveries would contend for the write lock and surface as `Failed`.
- Source advisors only run when the source type is resolvable, implements `ICanonicalName`, has an
  `IRepository<TSource>` registration, and has a matching `SchemataProcessSource` binding.

## See also

- [Engine](engine.md)
- [BPMN Engine](bpmn-engine.md)
- [HTTP Transport](http.md)
- [Event Integration](event.md)
- [Scheduling Integration](scheduling.md)
- [Expressions](../expressions/overview.md)
