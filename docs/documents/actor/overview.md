# Actor

The in-process actor runtime serializes messages for an address through a bounded mailbox. Use it to order work on one logical instance, such as writes to a Flow process, without sharing a caller's DI scope with that work.

## Where the code lives

- `src/Schemata.Actor.Skeleton/`: `ActorId`, `IActorSystem`, `IActorRef`, callbacks and persistence contracts.
- `src/Schemata.Actor.Foundation/Runtime/`: `InProcessActorSystem.cs`, `ActorInstance.cs`, `LogicalActorRef.cs`, `MailboxLoop.cs`, `ActorHostedService.cs` and `ActorStateStore.cs`.
- `src/Schemata.Actor.Foundation/Handlers/ActorRequestRoute.cs` and `Runtime/RequestDispatchingActor.cs`: the domain-command bridge.

## Routing and turn scopes

`ActorId(Type, Key)` identifies an activation within one runtime. `schema.UseActor(...)` installs the concrete runtime, and `Register<TActor>(type, args)` adds a spawn recipe to `IActorRegistry`. `GetAsync` uses that recipe when an address is absent and rejects an unregistered type in that case; `SpawnAsync(id, props)` can supply a recipe directly. Acquiring a reference does not wait for `OnStartedAsync` to finish. A retained reference resolves the current activation at send time and can reactivate a retired address using its retained recipe.

A callback sees the provider in `IActorContext.Services`, acquired through `IMessageExecutionScopeFactory`. The runtime restores message context, binds the turn identity, runs the callback and releases the scope before moving to the next queued item. Start and stop use the activation's captured context; receive turns use the send's supplied context or the retained reference's default. Actor constructors are resolved from the runtime provider; use the turn provider for scoped collaborators. A sending callback passes its own `ctx.Services` into `AskAsync` or `TellAsync`. An Ask to the same runtime and address fails before admission; multi-actor cycles are not detected.

## Mailbox and backpressure

The runtime uses one bounded, single-reader FIFO per activation. `SchemataActorOptions.MailboxCapacity` defaults to 1,024; senders wait for space when the channel is full. The runtime awaits each turn, including scope cleanup, before advancing the loop. Different addresses can execute concurrently. This is serialization, not thread affinity or a limit on the total number of callers waiting for space.

## Ask, Tell, and supervision

`TellAsync` completes on mailbox acceptance, not on execution. Losing a retirement race during admission can fail the send. `AskAsync` waits for a correlated reply. Its optional timeout covers retirement wait, mailbox admission and reply after the send starts; the caller's cancellation token also bounds the wait. If the caller gives up on an accepted Ask before its turn starts, the loop skips it when cancellation wins the claim. If the turn already started, cancellation signals `IActorContext.Stopping` without forcibly ending the callback or rolling back side effects.

`ReplyAsync` and `ReplyFaultAsync` record a provisional result. They do nothing for Tell. A successful turn completes its Ask after any state save and before turn-scope disposal. A receive or save exception faults the Ask instead of releasing its provisional reply. An Ask whose turn returns without recording a reply faults. Scope creation or restoration can fail before the actor receives the message; that faults the Ask without invoking receive supervision.

While the activation is running, `OnFailedAsync` can request a fresh actor instance (`true`) or abort the activation (`false`). A successful restart retains the mailbox and queued requests but replaces the in-memory instance. An abort faults pending Asks and can drop accepted Tells. Turn-scope cleanup failures can stop the activation even when a reply has already been sent.

## Activation and retirement

Manual stop and idle collection close admission and drain accepted turns. Startup runs before the first receive; a graceful stop during startup leaves accepted work eligible if startup succeeds. Startup failure aborts instead. The identity remains occupied until the retirement drain and cleanup finish. An already-retiring self-Tell is rejected rather than waiting for its own turn to finish.

The default scoped `IActorSystem` entry uses one host-owned runtime created through `IActorSystemFactory`. Resolve the entry from the caller's scope; the hosted service collects idle activations and shuts down that same runtime. `AddSchemataActorSystem<TFactory>()` replaces the factory for this path.

A custom singleton registered as `IActorSystem` before or after `AddSchemataActor()` supplies both actor calls and hosted lifetime when it also implements `IActorSystemLifetime`. The default factory is not called in this case. An explicit singleton `IActorSystemLifetime` registration takes precedence for the hosted callbacks. If it also implements `IActorSystem`, it supplies the runtime behind the default scoped entry. Otherwise, register a separate `IActorSystem` for calls. Resolving the default scoped entry with a lifetime-only override throws `InvalidOperationException` instead of creating an unmanaged runtime.

The hosted collector uses monotonic time. `IdleTimeout` defaults to 15 minutes and `IdleScanInterval` to one minute. Pending admission, queued work and executing turns keep the activation ineligible.

The hosted service begins retirement on application stopping and waits within the host's cancellation budget. When that budget expires, outstanding Asks fault and running turns receive a cancellation request; callbacks can continue and retain the identity slot until cleanup finishes. A later wait can observe that cleanup. The normal path runs `OnStoppedAsync` and disposes the actor, preferring asynchronous disposal. If the scope factory is already disposed, the runtime can skip the stop callback and dispose the actor directly.

## Named reminders

Delayed and recurring actor work uses durable named reminders through `IActorContext.ScheduleAsync(message, delay, reminderName, period)` and `IActorContext.CancelReminderAsync(reminder)` (backed by `IActorReminders` from `Schemata.Actor.Scheduling`). Calling `ScheduleAsync` or `CancelReminderAsync` without `IActorReminders` registered throws `FailedPreconditionException`.

Each schedule or cancel restores the invoking context in a fresh execution scope. The reminder
bridge owns the unit of work and uses `IScheduleTransaction<TJob, TExecution, IUnitOfWork>` to
enlist the registration and its pending occurrence in that transaction. Cancellation pauses the
registration, including one that has already fired, and preserves historical execution results.
The bridge releases the slot lock after commit, before scheduling observers run, so an observer
can cancel or rearm the same slot. Delivery checks the registration version before mailbox
admission and again when the turn starts, so a queued message from a superseded version cannot run.
Creation, cancellation, and delivery use the registered key of the closed reminder job type.
Cancellation and delivery require an exact, case-sensitive match with the persisted job key.
Changing that key does not rename a reminder; rearm the same reminder to replace its pending
occurrence under the new key.

## Persistence is opt-in

`UseActor(a => a.UsePersistence())` registers `ActorStateStore<>`. A participating actor implements `IPersistentActor`. Before the first receive turn on a new instance, the store loads the opaque state bytes if a row exists. After a successful callback, `SaveStateAsync` returns bytes to commit before reply, or `null` to skip the write. Restart reloads persisted state on the next eligible turn. Actors without both the interface and a resolved store do not read or write this state.

The store looks up the row by `(ActorType, ActorKey)` and writes through `IRepository<TActor>`. `schema.UseActor<TActor>()` selects the row type; the default is `SchemataActor`. Configure persistence for that type and supply its resource `Name` with an application repository-add advisor before canonical-name derivation. State rows are independent of authoritative domain data and cannot recover queued messages.

## Domain-command adapters

These opt-in bridges register Dispatch routes for selected requests. Dispatch runs validation and advisors in the dispatch scope. At the handler stage, `ActorRequestRoute` resolves the target address. With no address, it runs the route's default handler in the current dispatch scope. A nested request targeting the current runtime and address runs in the existing turn after its own advisors and uses the current actor's handler key. A different target enters its own mailbox via Ask, with captured `MessageContext`; `RequestDispatchingActor` runs the keyed handler with an `AdviceContext` bound to that turn. An explicit Ask to the current turn still fails.

| Bridge | Routed commands and key |
| --- | --- |
| `Schemata.Flow.Actor` | Complete activity, correlate message, run a scheduled event, deliver a signal to one process, terminate, and cancel a token. Key: the process canonical name. Start is unwrapped; the signal coordinator dispatches the routed command per target. |
| `Schemata.Push.Actor` | Add and remove subscription. The key joins `Owner`, `Provider` and `ProviderKey` with vertical bars. Sending push notifications and subscription reads are unwrapped. |
| `Schemata.Report.Actor` | Run and generate. Named requests use the resolved report canonical name, falling back to its name or the request key. Ad hoc requests without a report name run the keyed handler in the dispatch scope. |

The mailbox serializes calls that reach an actor request route. Direct handler calls and explicit keyed execution bypass the route.

## Event and scheduling adapters

- `Schemata.Actor.Event` registers each route and closed `IEventHandler<TEvent>` (`EventActorForwarder<TEvent>`) with `TryAddEnumerable` when you call `RouteEvent<TEvent, TRoute>()`, without selecting an event transport. Repeating the same route does not duplicate it; distinct explicit routes each run once, and routes returning `null` are skipped. `EventActorForwarder` captures `MessageContext` from the handler's `AdviceContext.ServiceProvider` and passes the original event to `IActorRef.TellAsync`. **Completion point:** event consumption completes on mailbox admission, not when the actor turn finishes executing; see the [Event overview](../event/overview.md).
- `Schemata.Actor.Scheduling` installs `IActorReminders`, `IActorReminderDeliveryGuard`, and the shared `ActorReminderJob<TJob>`. Register each reminder payload type explicitly with `services.AddActorReminderMessage<TMessage>(key)`; payloads encode and decode with `SchemataJson.Default` (ordinary `TellAsync` messages do not require registration). `ActorReminders` resolves the host or tenant `IScheduler<TJob, TExecution>` per invocation using the execution-side schedule/unschedule overloads, supports one-time (`OneTimeSchedule`) and recurring (`PeriodicSchedule` with explicit `NextRunTime = due`) reminders, and coordinates same-slot updates with `ActorReminderDeliveryGuard`. `ActorReminderJob<TJob>` delivers through `IActorRef.TellReminderAsync` using value-only `ActorReminderFire(Slot, Job, Version)` metadata; mailbox admission waits for space outside the lock and rechecks `Active` + generation under the lock before `TryWrite`, and turn entry rechecks `Active` or `Completed` in the same generation in the turn's scope before invoking `OnReceiveAsync`. Explicitly canceling a `Completed` reminder transitions it to `Paused` with a new generation without changing the terminal execution row, blocking queued turns that have not yet started.

## Caveats

The runtime is process-local. Neither a successful Tell nor persisted actor state makes the mailbox durable. Keep database concurrency controls for writers in other processes. Keep mutable application entities, provider-owned services and live `AdviceContext` instances out of messages.

## See also

- [Actor guide](../../guides/actor.md)
- [Serialize Flow process writes](../../cookbook/actor-process-serialization.md)
- [Dispatch scopes](../dispatch/overview.md#scoped-execution)
- [Event overview](../event/overview.md)
- [Scheduling jobs](../scheduling/jobs.md)
