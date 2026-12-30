# Push control plane

The Push control APIs manage caller-owned subscription addresses and submit immediate, queued, or scheduled delivery requests. HTTP and gRPC adapt to the same dispatch requests; neither operates as a browser push service.

## Where the code lives

- `src/Schemata.Push.Http/Controllers/PushController.cs` and `Features/SchemataPushHttpFeature.cs`: HTTP routes and optional endpoint authentication.
- `src/Schemata.Push.Grpc/PushControlGrpcService.cs`, `PushControlModels.cs`, `PushControlMethodProvider.cs`, `PushGrpcModel.cs`, and `SendPushOptionsSurrogate.cs`: mapped unary methods, marshalling, and duration conversion.
- `src/Schemata.Push.Foundation/Handlers/PushControlHandler.cs`, `Handlers/ChangePushMembershipHandler.cs`, `PushAuthorizationRegistration.cs`, and `Linking/PushLinkContributor.cs`: shared commands, optional security advisors, and list links.
- `src/Schemata.Push.Skeleton/Control/IPushControlPolicy.cs`, `Control/IPushSubscriptionControlPolicy.cs`, `DefaultPushOwnerResolver.cs`, and `Models/PushSubscriptionModels.cs`: fail-closed control policies, owner resolution, and subscription projections.

## Endpoints

On the Push builder, activate `MapHttp()` or `UseGrpc()` from the corresponding adapter package. The gRPC interface is `schemata.push.v1.PushControl`. When gRPC reflection is enabled, the mapped methods are described from the same `PushGrpcModel` used by the server marshallers.

| Action | HTTP | gRPC | Default permission |
| --- | --- | --- | --- |
| Create | `POST /v1/push/subscriptions` | `Create` | `push.subscriptions.create` |
| List | `GET /v1/push/subscriptions` | `List` | `push.subscriptions.get` |
| Delete | `DELETE /v1/push/subscriptions` | `Delete` | `push.subscriptions.delete` |
| Pause | `POST /v1/push/subscriptions:pause` | `Pause` | `push.subscriptions.pause` |
| Resume | `POST /v1/push/subscriptions:resume` | `Resume` | `push.subscriptions.resume` |
| Rotate credentials | `POST /v1/push/subscriptions:rotate` | `Rotate` | `push.subscriptions.rotate` |
| Replace binding | `POST /v1/push/subscriptions:rebind` | `Rebind` | `push.subscriptions.rebind` |
| Join channel | `POST /v1/push/subscriptions:joinChannel` | `JoinChannel` | `push.subscriptions.joinChannel` |
| Leave channel | `POST /v1/push/subscriptions:leaveChannel` | `LeaveChannel` | `push.subscriptions.leaveChannel` |
| Subscribe to topic | `POST /v1/push/subscriptions:subscribeTopic` | `SubscribeTopic` | `push.subscriptions.subscribeTopic` |
| Unsubscribe from topic | `POST /v1/push/subscriptions:unsubscribeTopic` | `UnsubscribeTopic` | `push.subscriptions.unsubscribeTopic` |
| Send | `POST /v1/push/subscriptions:send` | `Send` | `push.send` |

In a host that maps services directly, `AddSchemataPushHttp()` adds the controller application part and link route provider; install `AddControllers()`, `AddSchemataJsonSerializer()`, and `AddSchemataJsonTraits()` for MVC routing and the Schemata JSON wire shape, map controllers, and install `UseSchemataExceptionHandler()` for structured HTTP exceptions. `AddSchemataPushGrpc()` registers the Push gRPC service, model, and method provider; install `AddSchemataGrpcTransport()` for gRPC server registration, shared interceptors, and reflection, and call `MapSchemataPushGrpc()` to map the service. Install the Push runtime and secure these mappings separately.

## Trust boundary

Mapping alone adds neither dispatcher authentication nor permission enforcement. Configure a host authentication handler with `schema.UseAuthentication(...)` and the matcher with `schema.UseSecurity(...)` from `Schemata.Security.Foundation`. On the Push builder, call `WithAuthentication().WithAuthorization()` to activate both dispatcher checks. An explicit `WithAuthentication("SchemeName")` also attaches the selected scheme and an authenticated-user requirement at the mapped HTTP or gRPC surface. Without a scheme argument, the dispatcher advisor checks the principal already supplied by the host. The permission names above are matcher inputs, not required ASP.NET Core named policies.

Both adapters pass the host principal to the shared control request. Subscription operations derive the owner from `IPushOwnerResolver`, never from request data. The default visits authenticated identities in order. For each identity it uses `sub` if present, otherwise the name identifier, and skips blank results. If none resolves, the handler rejects the request.

In addition to configured authentication and permission checks, Push enforces these admission policies:

- `IPushSubscriptionControlPolicy` (keyed by provider name) approves registration, rotation and replacement. On existing subscriptions, Push resolves the provider from the authorized binding. A missing policy denies these operations with `403` / `PERMISSION_DENIED`. `IPushRegistrationValidator` validates managed material. Initial memberships require approval from `IPushSubscriptionMembershipPolicy`.
- `IPushSubscriptionMembershipPolicy`: joins and subscriptions require approval for the requested channel or topic, even when the relationship already exists. Leaving and unsubscribing still require authorized management access. Once removal commits, subsequent sends and retries check the original membership before transmitting.
- `IPushAudiencePolicy`: authorizes the normalized audience before subscription lookup or scheduling. Register a policy that explicitly allows broadcasts to use `BroadcastTarget`, including from trusted application code.
- `IPushControlPolicy` (keyed by provider name): receives the normalized notification, execution mode, trusted submission time and requested `At`. Push excludes providers without a policy and providers whose policy denies the caller. If none can be used, the submission returns HTTP `403` / `PERMISSION_DENIED`. Two transports registered for a selected key are a host configuration error.

In-process management callers can dispatch the same control requests with a trusted `Principal` (excluded from JSON). The four membership methods on `IPushSubscriptionManager` dispatch the same action requests as HTTP and gRPC. Owner-based and delivery facade methods use their respective trusted application paths.

## Subscription results

Create takes the provider, its stable enrollment key and optional metadata. Delete takes `subscription`, `binding_version`, and `timestamp` in its JSON body, or the corresponding gRPC `DeletePushSubscriptionCommand` fields 3–5. Use the versions from the management view. The default HTTP serializer uses snake_case property and dictionary names and kebab-case enum strings.

- Create returns HTTP `201` or a populated gRPC view for an existing live subscription or an applied create or restore. If a repository mutation returns no write, HTTP returns `204` and gRPC returns an empty `PushSubscriptionView`. A storage collation collision on the owner, provider and key returns HTTP `409` or gRPC `ALREADY_EXISTS`.
- Delete returns HTTP `204` or an empty gRPC response when removal applies or the reference is absent in the authorized owner scope. An obsolete version on an active binding returns HTTP `409` / `ABORTED`. A repository veto returns HTTP `412` / `FAILED_PRECONDITION`.
- The nonempty Create view and List entries contain `uid`, canonical name, provider, `binding_version`, `timestamp`, channels, topics, the administrative pause flag and create/update times. Addresses, credentials, protocol state and metadata stay outside the view. Managed `Create` accepts the input-only registration described in [subscriptions](subscriptions.md). The gRPC registration message places the address and credential map directly in `Registration`; HTTP places them inside `registration.binding`.

### Binding changes

Pause, Resume, Rotate and Rebind use `subscription`, `binding_version`, and `timestamp`, or `ChangePushSubscriptionCommand` fields 1–3. Rotate adds `registration.binding` in HTTP (`Registration` in gRPC) and retains the existing address and binding version. Rebind accepts the full `registration` and optional `metadata` and changes the binding version. Neither action exposes the material in its result. Pause and Resume take only the reference and versions; changing the pause leaves memberships and protocol permission intact.

An applied operation returns the updated management view. A stale version returns HTTP `409` / `ABORTED`; an absent or foreign subscription returns HTTP `404` / `NOT_FOUND`. Use the current version for the next management write. Consent tickets and verification proofs follow the provider's protected callback path; see [HTTP Web Hooks consent](cloud-events.md#http-web-hooks-consent).

### Membership actions

Each action returns the current credential-free subscription view (HTTP `200` or gRPC `PushSubscriptionView`). Send JSON `subscription`, `binding_version`, `timestamp`, and `value`, or a gRPC `ChangePushMembershipCommand` with `Subscription`, `BindingVersion`, `Timestamp`, and `Value` (fields 1–4). The subscription is the canonical name from Create or List; the two versions are GUIDs. The action chooses the set and the direction.

A subscription outside the resolved owner domain or already retired returns HTTP `404` or gRPC `NOT_FOUND`. An obsolete binding version or a concurrent change that prevents the write returns HTTP `409` or gRPC `ABORTED`. A change that would leave the selected set over a [membership limit](subscriptions.md#changing-memberships) returns HTTP `400` or gRPC `INVALID_ARGUMENT` without writing.

### List pagination

List returns one page of the resolved owner's subscriptions, ordered by `uid`, with an optional provider filter. Owner and provider comparisons are ordinal, even when storage uses a case-insensitive collation.

| | HTTP | gRPC |
| --- | --- | --- |
| Request | Query parameters `provider`, `page_size`, and `page_token` | `ListPushSubscriptionsQuery`: `Provider` (field 1), `PageSize` (field 2), `PageToken` (field 3) |
| Response | `subscriptions` and `next_page_token` | `ListPushSubscriptionsResult`: repeated `Subscriptions` (field 1), `NextPageToken` (field 2) |

Omit the page size or send `0` to use the default of 25. A size above 100 is reduced to 100. The host can change both limits with `SchemataResourceOptions.DefaultPageSize` and `MaxPageSize`. A negative size returns HTTP `400` or gRPC `INVALID_ARGUMENT`.

Request the first page without a token. To continue, send the returned opaque token with the same resolved owner and provider filter; the page size can change. An absent or empty next token marks the end, including when the last page contains exactly the requested number of rows. Malformed tokens, tokens for another owner or provider filter, and continuations outside the current results return HTTP `400` or gRPC `INVALID_ARGUMENT`. Configured authentication and authorization apply to each page. A token never grants access, and separate requests do not share a snapshot of the collection.

The application’s Data Protection key ring must be available to each host that accepts tokens for the same collection. The List link contributor uses provider names from the current page. With links configured, an unfiltered response can offer provider-filtered alternatives; a filtered response can offer the all-providers alternative. These links select a new filter; use the continuation token to advance the current filter.

## Send

| Input or result | HTTP | gRPC |
| --- | --- | --- |
| Identity and mode | `id` (single-line string), `mode` (`immediate`, `queued`, or `scheduled`; required), and `at` (required for `scheduled`, forbidden otherwise). | `Id`, `Mode` (`PushWireMode`: `Immediate`, `Queued`, or `Scheduled`; `Unspecified` is invalid), and `At` (`DateTime?`). |
| Content | `content`: closed `{ contract, media_type, bytes }` object (`bytes` is Base64-encoded). | `Content`: `PushContentMessage` with `Contract`, `MediaType`, and `Bytes`. |
| Target | Required `target.kind`: `recipient`, `channel`, `topic`, `fixed`, `broadcast`, or `custom`. Fixed `endpoints` carry `subscription` and `binding_version`. | Required `PushTargetMessage.Kind`: `Recipient`, `Channel`, `Topic`, `Fixed`, `Broadcast`, or `Custom`. Fixed `Endpoints` (field 8) carry `Subscription` and `BindingVersion` as strings. |
| Business metadata | Optional `subject`, `source`, and `occurred_at`. Supply the business topic as `target.topic`. | Optional `Subject` (field 8), `Source` (10), and `OccurredAt` (11). Supply the business topic as `Target.Topic` (field 2). `At` and `OccurredAt` are interpreted as UTC timestamps. |
| Options | `options` (`priority`, `time_to_live`, `collapse_key`, `dedup_id`) ; TTL uses a JSON `TimeSpan` string. | `Options` (`Priority`, `google.protobuf.Duration`-shaped `TimeToLive`, `CollapseKey`, `DedupId`) |
| Response | HTTP `200` returning polymorphic `PushResult` (`kind: "executed"` with `report` and optional `fallback_reason`, or `kind: "accepted"` with `operation`). | `SendPushResult` with `NotificationId`, `Requested`, `Actual`, optional `FallbackReason`, and mutually exclusive `Report` (containing single-layer `TransportOutcome` items) or `Operation`. |

`Recipient`, `Channel`, `Topic`, `Custom`, and `Fixed` require `subject`, `channel`, `topic`, a registered `custom_kind`, and a nonempty `endpoints` list, respectively. `Recipient`, `Channel`, and `Fixed` can carry a business topic without changing the audience. An omitted optional topic stays absent; an explicit empty or whitespace topic is invalid. Omitted target or mode and unknown kinds are invalid. The caller does not choose providers. Omitted priority uses `Normal`; explicit `Low` stays `Low`. Both adapters bind the request and execute the same `SendPushRequest` through `IRequestExecutor`.

Push collapses identical fixed subscription and binding-version pairs in first-seen order. A missing or invalid subscription name, all-zero version, or conflicting versions for one subscription return HTTP `400` or gRPC `INVALID_ARGUMENT` before scheduling. Custom target parameter keys are ordinal. HTTP `target.params` carries string or null values. In gRPC `PushTargetMessage.Params` is a repeated `PushParameter` (field 6), with `Key` (field 1) and optional `Value` (field 2). Omitted `Value` and an explicitly empty string remain distinct; duplicate keys return `INVALID_ARGUMENT`.

HTTP accepts a TTL string like `"00:00:30"`. The gRPC TTL conversion accepts the full signed .NET `TimeSpan` range at 100 ns precision. It rejects sub-tick values, nanoseconds outside ±999,999,999, conflicting signs, and overflow. Repeated duration submessages merge raw fields before final validation: subsequent scalar values replace preceding ones, including explicit zero. Clients using [`google.protobuf.Duration`](https://github.com/protocolbuffers/protobuf/blob/main/src/google/protobuf/duration.proto) validators should stay within its narrower ±10,000-year range and use tick-aligned values. See [protobuf embedded-message merging](https://protobuf.dev/programming-guides/encoding/#last-one-wins).

## Extension points

- Replace `IPushOwnerResolver` to translate identity claims to the owner addresses used by your transports.
- Register keyed `IPushSubscriptionControlPolicy` implementations for providers that allow caller self-registration, and keyed `IPushControlPolicy` implementations to constrain control-plane sends.
- The configured access provider takes precedence when it returns a definite decision. If claims are checked, the matcher uses the exact permission from the configured `IPermissionResolver`, including explicitly supplied names that resemble generated names. The built-in resolver uses the keyed defaults listed above for the selected subscription type. See [Security](../security.md).
- Use [delivery advisors](dispatch.md#extension-points) to filter each target uniformly across internal and control-plane callers.

## Standards and caveats

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-127](https://google.aip.dev/127): publish an annotated HTTP binding for each RPC and use its JSON representation | **Not implemented:** independent MVC routes and JSON models; Delete binds a body, which the AIP forbids for transcoded DELETE. | **Not implemented:** the mapped descriptor does not declare `google.api.http` bindings. |
| [AIP-136](https://google.aip.dev/136): custom side-effecting method convention | **Partial:** Send is `POST` with the matching `:send` suffix, but has no annotated body binding. | **Partial:** the method has no `Async` suffix, but uses `Send` rather than a verb plus noun and does not use the recommended request/response message names. |
| [AIP-211](https://google.aip.dev/211): authorize before request validation | **Partial:** enabled dispatcher checks precede handler validation and reads; MVC binding may reject input first. | **Partial:** enabled checks precede handler validation and reads; protobuf deserialization and duration rejection can occur first. |
| [AIP-147](https://google.aip.dev/147): omit stored endpoint credentials from subscription responses | **Enforced:** Create/List project a credential-free view with opaque `canonical_name` and `binding_version`. | **Enforced:** Create/List project a credential-free view with opaque `CanonicalName` and `BindingVersion`. |
| AIP-147: indicate presence of optional sensitive data without revealing it | **Not implemented:** the view has no presence flag or obfuscated value for optional metadata. | **Not implemented:** the view has neither field. |
| Provider-specific admission | **Extension point:** a keyed policy receives the normalized submission before scheduling or delivery. | **Extension point:** the same policy runs after binding. |
| Decide whether this caller may submit the selected notification | **Application responsibility:** define each installed provider’s admission policy. | **Application responsibility:** define the same policy for gRPC callers. |
| [AIP-158](https://google.aip.dev/158): optional page size with a default, cap, and negative-size error | **Enforced:** optional `page_size`, with negative values returning `400`. | **Enforced:** optional `PageSize`, with negative values returning `INVALID_ARGUMENT`. |
| AIP-158: finite page and continuation until the end | **Enforced:** one JSON result with `subscriptions` and a continuation when more rows exist. | **Enforced:** unary result with repeated subscriptions in field 1 and continuation in field 2. |
| AIP-158: accept page-size changes and bind other inputs | **Enforced:** the token binds owner and provider filter, not page size. | **Enforced:** each List call uses the same binding rules. |
| AIP-158: opaque tokens convey continuation only | **Enforced:** protected tokens never grant access. Enabled authentication and authorization apply to each page. | **Enforced:** the same token and configured security rules apply to each call. |
| [AIP-164](https://google.aip.dev/164): soft delete and recovery | **Partial:** the default repository hides removed rows from List; Delete returns no resource, the view lacks delete/purge times, and a matching Create restores the row (rotating `binding_version`) instead of a named Undelete method. A missing address is accepted. | **Partial:** List also omits removed rows; Delete returns an empty message, the view lacks delete/purge times, and Create is the only restore path. A missing address is accepted. |
| [AIP-142](https://google.aip.dev/142): common duration type for TTL | **Partial:** `TimeSpan` JSON is not the protobuf Duration JSON representation. | **Partial:** the advertised Duration field has a wider range and coarser precision than the protobuf standard. |
| [AIP-193](https://google.aip.dev/193): structured errors | **Partial:** exceptions mapped by the shared middleware get the structured error body; host authentication and MVC failures can take other paths. Send outcomes are per-endpoint application result entries, not per-endpoint `google.rpc.Status` values. | **Partial:** the shared interceptor maps application exceptions to canonical status with details; early server failures can bypass it. Send outcomes are per-endpoint application result entries, not per-endpoint status messages. |

## See also

- [Push overview](overview.md)
- [Subscriptions](subscriptions.md)
- [Dispatch and Web Push delivery](dispatch.md)
- [Transport surfaces](../transport-surfaces.md)
