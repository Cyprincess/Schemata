# Push subscriptions

A managed subscription binds one owner to one receiving endpoint. The same owner can register several browsers or partner endpoints independently.

## Where the code lives

- `src/Schemata.Push.Skeleton/Entities/SchemataPushSubscription.cs`: persisted binding, versions and memberships.
- `src/Schemata.Push.Foundation/Handlers/`: enrollment, listing, removal and conditional changes.
- `src/Schemata.Push.Foundation/Advisors/`: binding identity and protection in the repository mutation pipeline.
- `src/Schemata.Push.Foundation/SubscriptionTargets.cs`: versioned endpoint projection and exact lookup.

## Address, version and persistence

`SchemataPushSubscription` uses the `SchemataPushSubscriptions` table, a `Uid` primary key and the `pushSubscriptions/{push_subscription}` canonical-name pattern. `Owner` is a canonical resource name; users and applications can both own subscriptions. Supply a stable, non-sensitive `ProviderKey` per owner and provider. Pass the actual address and any credentials in `PushSubscriptionRegistration.Binding`. The provider validates registration material before Push protects it. Instances that read managed bindings or receive managed subscription commands share the Data Protection key ring.

`Channels` and `Topics` are separate, explicit sets. Push keeps the first occurrence of each ordinal value. `PushSubscriptionOptions` bounds identifier length and distinct member count per nonempty set. Enrollment and membership writes reject a resulting set that exceeds a limit without truncating it. An optional non-empty `webpush.browser` label grants no membership.

- Creation, rebinding, restoration and changes to the owner, provider, key or canonical name issue a new `BindingVersion`. Restoration and replacement start with any explicitly supplied memberships and clear prior protocol state.
- Credential rotation, administrative pause and protocol state updates preserve `BindingVersion`. Applied changes advance `Timestamp`. Push manages verification revisions, single-use consent challenges, quota, and protocol backoff in protected state on the same row. A state write cannot grant permission to a replacement or a later credential revision. Administrative resume clears the operator's pause without overriding that protocol state.
- `ISubscriptionTargets` projects visible endpoints and resolves an exact live provider, reference and binding version. A restored endpoint cannot satisfy a delivery plan for the deleted binding.

Register a repository and a naming advisor for the subscription type selected by `UsePush()`. The application's add advisor supplies `Name`. Standard [repository traits](../entity/traits.md) supply identifier and timestamp behavior, concurrency stamps and soft-delete filtering. The `(Owner, Provider, ProviderKey)` index speeds lookup; add a unique constraint when other writers share the table.

Logical audiences expand against committed bindings when execution starts. Channel and topic filtering use the [repository’s exact collection membership capability](../repository/providers.md#predicate-preparation) before paging. A backend without that capability fails channel and topic delivery as unsupported. Recipient and fixed targets do not depend on it.

## IPushSubscriptionManager

| Method | Default behavior |
| --- | --- |
| `GetForOwnerAsync` | Reads one page at a time, matching the owner and optional provider ordinally. Each page reads current subscription values, including changes made in the same service scope. |
| `AddAsync` | Creates or restores a row by its exact owner, provider and key in a serializable transaction. An identical active managed registration returns the same row. A storage collation collision, or different material, metadata or memberships for an active managed binding, fails with `AlreadyExistsException`. A repository veto returns null. |
| `RotateAsync` | Replaces credentials for the same address and clears protocol state from the previous credential revision. |
| `RebindAsync` | Validates and replaces material, metadata and initial memberships, then issues a new version under the same subscription reference. Omitted metadata is cleared. |
| `UpdateStateAsync` | Replaces or clears protected protocol state conditionally by binding version and timestamp. |
| `JoinChannelAsync` / `LeaveChannelAsync` | Add or remove one explicit channel on the caller's authorized binding. |
| `SubscribeTopicAsync` / `UnsubscribeTopicAsync` | Add or remove one explicit topic on the caller's authorized binding. |
| `PauseAsync` / `ResumeAsync` | Conditionally pause or resume delivery to the exact binding without altering its protocol consent or memberships. |
| `RemoveAsync` | Revokes the canonical reference at its expected binding version and timestamp. An absent row is a no-op; a stale active binding returns `AbortedException` and a veto returns `FailedPreconditionException`. |
| `ExistsAsync` | Checks whether the matching owner/provider/key is visible. |

## Ownership and projection

Owner-based application and background management calls supply the authorized owner explicitly. Membership actions take a trusted principal instead. The [control plane](control-plane.md#trust-boundary) uses `IPushOwnerResolver` to resolve the owner, including delegation from trusted caller context. With `UseOwner()`, the [repository owner filter](../repository/ownership.md#extension-points) uses that owner during management. Delivery reads outside a management operation use the host's repository owner policy.

The [control view](control-plane.md#subscription-results) exposes identity, version, timestamps, memberships and administrative pause. Addresses, credentials, protocol state and metadata stay outside the view. Generic Resource mappings need separately designed representations and authorization.

## Changing memberships

Send the canonical subscription reference, its `BindingVersion`, the last observed `Timestamp`, and one identifier. Membership actions work with empty sets and do not re-enroll the endpoint. Channel `ops`, topic `ops`, and channel `Ops` are independent.

An applied change advances `Timestamp` and preserves `BindingVersion`, protocol state, and the other set. A write requires the current timestamp; a concurrent write returns `AbortedException` and leaves the winning set intact. Joining an existing value or leaving an absent value on the same binding succeeds without a write, even when replayed with the previous timestamp. Joining still requires current admission. A stale binding version fails even for a no-op. Retired subscriptions are outside the active view; joining does not restore them.

If the host tightens membership limits, an actual change must leave the selected set within the current limits. Removing an identifier that exceeds the current length limit is allowed if the remaining set meets the limits.

`IPushSubscriptionMembershipPolicy` approves channel joins and topic subscriptions as well as normalized initial memberships on enrollment and rebinding. Trusted owner-based enrollment and rebinding pass a null principal to this policy. Leaving a channel or unsubscribing from a topic requires authority to manage the subscription, even if the host has withdrawn permission to join.

## Extension points

`UsePush<TPushSubscription>()` selects a derived entity. A keyed `IPushRegistrationValidator` validates managed material and metadata for the installed provider. The optional `Schemata.Push.Actor` bridge serializes enrollments by address identity and revocations by subscription reference. Conditional writes still protect concurrent changes to a binding.

## See also

- [Push overview](overview.md)
- [Dispatch](dispatch.md)
- [Control plane](control-plane.md)
- [Repository ownership](../repository/ownership.md)
