# Push subscriptions

A subscription associates an owner with a transport endpoint. Transports that keep their own connection state can ignore the table.

## Where the code lives

- `src/Schemata.Push.Skeleton/Entities/SchemataPushSubscription.cs`: table, traits, and address index.
- `src/Schemata.Push.Foundation/DefaultPushSubscriptionManager.cs`: dispatcher-backed application facade.
- `src/Schemata.Push.Foundation/Handlers/`: `AddPushSubscriptionHandler.cs`, `RemovePushSubscriptionHandler.cs`, `GetPushSubscriptionsHandler.cs`, and `ExistsPushSubscriptionHandler.cs`.

## Address and persistence

`SchemataPushSubscription` uses the `SchemataPushSubscriptions` table, a `Uid` primary key, and the `pushSubscriptions/{push_subscription}` canonical-name pattern. `Owner` is a string resource reference. The manager uses it as an address, not as proof of identity; its predicates compare the stored owner and provider values. `ProviderKey` is the endpoint address, and `Metadata` holds transport-specific key-value pairs.

Register a repository and a naming advisor for the subscription type selected by `UsePush()`. The add handler sets `Owner`, `Provider`, `ProviderKey`, and `Metadata`; the application's repository add advisor supplies `Name`. Standard [repository traits](../entity/traits.md) supply identifier and timestamp behavior, concurrency stamps, and soft-delete filtering. The built-in `(Owner, Provider, ProviderKey)` index speeds address lookup but does not enforce uniqueness.

## IPushSubscriptionManager

| Method | Default behavior |
| --- | --- |
| `GetForOwnerAsync(owner, provider, ct)` | Finds rows for the exact owner; a non-null provider adds a provider filter. The query materializes the matching rows before the facade yields them. |
| `AddAsync(owner, provider, providerKey, metadata, ct)` | In a serializable unit of work, searches the triple including soft-deleted rows. Returns a live match unchanged, restores a retained deleted match with the new metadata, or creates a row. |
| `RemoveAsync(owner, provider, providerKey, ct)` | Looks up a visible match and asks `IResourceMutation` to delete it. A missing match is a no-op. |
| `ExistsAsync(owner, provider, providerKey, ct)` | Checks for a visible matching triple. |

`AddAsync` returns null when the repository mutation does not apply a create or restore. A blocked create leaves no row; a blocked restore leaves the retained row deleted. Repeating an add for a live row does not refresh its metadata. `RemoveAsync` returns no write outcome; use a subsequent read if you need to establish that an advisor permitted deletion.

## Ownership interaction

The manager takes an explicit owner and is intended for trusted callers. The [control handler](control-plane.md#trust-boundary) instead derives the owner from the authenticated caller for subscription actions. Neither action authorization nor the control response projection applies to direct calls to the manager.

If the application enables repository ownership advisors, their owner predicate can further restrict reads, including the lookup during add. Under the repository's default `OnNullOwnerPolicy.Reject`, a missing resolved owner is a permission error. Account for this when a background transport looks up endpoints without the original caller. The default manager does not bypass repository owner predicates.

## Extension points

`UsePush<TPushSubscription>()` selects a derived subscription entity. Hosts can enforce the address uniqueness invariant in their schema if other writers must share it. The optional `Schemata.Push.Actor` bridge serializes default add and remove handlers with the same subscription routing key. It does not serialize dispatch, reads, or writes made directly through the repository.

## Caveats

Push activation does not publish the entity through the generic Resource transports. If the application separately registers Resource CRUD, design its request, detail, and summary models and its access policy before exposing the table. The dedicated control API omits endpoint keys and metadata in its subscription results; a separately mapped CRUD API does not inherit that projection.

## See also

- [Push overview](overview.md)
- [Dispatch](dispatch.md)
- [Control plane](control-plane.md)
- [Repository ownership](../repository/ownership.md)
