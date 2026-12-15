# Pending events

`Schemata.Entity.Event` publishes events buffered by an entity after the entity's resource mutation commits. Use it when a consumer should receive an event only after the underlying data is durable.

## Where the code lives

| Item | Path |
| --- | --- |
| Entity buffer contract | `src/Schemata.Event.Skeleton/IHasPendingEvents.cs` |
| Aggregate implementation | `src/Schemata.Domain.Skeleton/AggregateBase.cs` |
| Advisor registration | `src/Schemata.Entity.Event/Extensions/SchemataRepositoryBuilderEventExtensions.cs` |
| Publication callback | `src/Schemata.Entity.Event/Advisors/AdviceCommittedPendingEvents.cs` |
| Staging and callback enlistment | `src/Schemata.Entity.Repository/ResourceMutation.cs` |

## Wiring

Append `.UseEvent()` to the existing repository builder chain. Register an `IEventBus` in the same application. The advisor resolves its bus when a resource mutation that stages a write prepares committed callbacks, before the unit can commit.

Direct repository writes do not use this bridge. Stage through `IResourceMutation<TEntity>` to publish the entity buffer; standard resource mutations use that path. Creates, updates and deletes can all have pending events.

## Writing an entity that participates

Implement `IHasPendingEvents` with a buffer that `DequeuePendingEvents()` returns and clears, or derive from `AggregateBase` to use its implementation:

```csharp
using Schemata.Domain.Skeleton;
using Schemata.Event.Skeleton;

public sealed class Invoice : AggregateBase
{
    public bool Settled { get; private set; }

    public void Settle()
    {
        Settled = true;
        Raise(new InvoiceSettled(Uid));
    }
}

public sealed record InvoiceSettled(System.Guid InvoiceUid) : IEvent;
```

The application calls `Settle()` on a persisted invoice, then stages the containing change through its resource mutation owner. The example uses the persisted invoice's `Uid` in the event payload; it does not define the invoice's repository or resource registration.

## Publication order and failure

For `MutationResult.Applied`, the advisor's `Prepare` captures the entity and returns a callback. It does not dequeue or publish while staging. The unit of work runs the callback in the resource segment, after repository notifications such as query-cache generation publication. Within the resource segment, advisor order is `Orders.Max - 1_000`. If several callbacks capture one entity, the first callback drains the current buffer.

## Caveats

- Rollback and unknown completion do not run committed callbacks. The bridge does not clear the entity's buffer on rollback; do not reuse a failed operation's buffered entity as if it were freshly loaded.
- The data commit precedes publication. If publishing one event fails, the callback stops, but the entire buffer was dequeued before that point. The commit remains durable, and the bridge supplies neither a persistent outbox nor an automatic retry.

## See also

- [Unit of work](../repository/unit-of-work.md#committed-notifications)
- [Mutation pipeline](../repository/mutation-pipeline.md#resource-mutation-owner)
- [Event providers](../event/providers.md)
