# Push control plane

The Push control APIs manage caller-owned subscription addresses and request immediate delivery. HTTP and gRPC adapt to the same dispatch requests; neither operates as a browser push service.

## Where the code lives

- `src/Schemata.Push.Http/Controllers/PushController.cs` and `Features/SchemataPushHttpFeature.cs`: HTTP routes and optional endpoint authentication.
- `src/Schemata.Push.Grpc/PushControlGrpcService.cs`, `PushControlMethodProvider.cs`, `PushGrpcModel.cs`, and `SendPushOptionsSurrogate.cs`: mapped unary methods, marshalling, and duration conversion.
- `src/Schemata.Push.Foundation/Handlers/PushControlHandler.cs`, `PushAuthorizationRegistration.cs`, and `Linking/PushLinkContributor.cs`: shared commands, optional security advisors, and list links.
- `src/Schemata.Push.Skeleton/DefaultPushOwnerResolver.cs` and `Models/PushSubscriptionModels.cs`: owner resolution and subscription projections.

## Endpoints

On the Push builder, activate `MapHttp()` or `UseGrpc()` from the corresponding adapter package. The gRPC interface is `schemata.push.v1.PushControl`. When gRPC reflection is enabled, the mapped methods are described from the same `PushGrpcModel` used by the server marshallers.

| Action | HTTP | gRPC | Default permission |
| --- | --- | --- | --- |
| Create | `POST /v1/push/subscriptions` | `Create` | `push.subscriptions.create` |
| List | `GET /v1/push/subscriptions?provider=` | `List` | `push.subscriptions.get` |
| Delete | `DELETE /v1/push/subscriptions` | `Delete` | `push.subscriptions.delete` |
| Send | `POST /v1/push/subscriptions:send` | `Send` | `push.send` |

In a host that maps services directly, `AddSchemataPushHttp()` adds the controller application part and link route provider; install `AddControllers()`, `AddSchemataJsonSerializer()`, and `AddSchemataJsonTraits()` for MVC routing and the Schemata JSON wire shape, map controllers, and install `UseSchemataExceptionHandler()` for structured HTTP exceptions. `AddSchemataPushGrpc()` registers the Push gRPC service, model, and method provider; install `AddSchemataGrpcTransport()` for gRPC server registration, shared interceptors, and reflection, and call `MapSchemataPushGrpc()` to map the service. Install the Push runtime and secure these mappings separately.

## Trust boundary

Mapping alone adds neither dispatcher authentication nor permission enforcement. Configure a host authentication handler with `schema.UseAuthentication(...)` and the matcher with `schema.UseSecurity(...)` from `Schemata.Security.Foundation`. On the Push builder, call `WithAuthentication().WithAuthorization()` to activate both dispatcher checks. An explicit `WithAuthentication("SchemeName")` also attaches the selected scheme and an authenticated-user requirement at the mapped HTTP or gRPC surface. Without a scheme argument, the dispatcher advisor checks the principal already supplied by the host. The permission names above are matcher inputs, not required ASP.NET Core named policies.

Both adapters pass the host principal to the shared control request. Subscription operations derive the owner from `IPushOwnerResolver`, never from request data. The default visits authenticated identities in order. For each identity it uses `sub` if present, otherwise the name identifier, and skips blank results. If none resolves, the handler rejects the request. Send does not resolve an owner. Treat `push.send` as an operator capability: it allows caller-chosen targets, including broadcast.

In-process management callers can dispatch the same control requests with a trusted `Principal` (excluded from JSON). Direct calls to the [delivery and subscription facades](overview.md) bypass the control checks.

## Subscription results

Create and Delete take the provider and provider key; Create also accepts a metadata map. Delete takes its address in the HTTP request body or the gRPC command. List materializes the resolved owner's subscriptions and optionally filters by provider. The default HTTP serializer uses snake_case property and dictionary names and kebab-case enum strings. The gRPC model uses its own protobuf field names and enum values.

- Create returns HTTP `201` or a populated gRPC view for an existing live subscription or an applied create or restore. If a repository mutation returns no write, HTTP returns `204` and gRPC returns an empty `PushSubscriptionView`.
- Delete returns HTTP `204` or an empty gRPC response. A missing row is not an error; the response does not establish that an advisor permitted removal.
- The nonempty Create view and List entries contain `uid`, canonical name, provider, and create/update times. They omit endpoint addresses and metadata, and the gRPC request map contains string values rather than nullable entries.

The List link contributor uses only provider names. With links configured, an unfiltered response can offer provider-filtered alternatives; a filtered response can offer the all-providers alternative.

## Send

| Input or result | HTTP | gRPC |
| --- | --- | --- |
| Message | `message` accepts any JSON value. An omitted member is invalid; explicit JSON `null` is a payload. | `MessageJson` is JSON text. The service parses and clones the root; malformed text produces `INVALID_ARGUMENT` before dispatch. Omit the field to represent a missing message; send the text `null` for a null payload. |
| Target | `target.kind` is `recipient`, `channel`, `topic`, `broadcast`, or `custom`. | `TargetKind` selects the shape, with the data in the command's target fields. `Unspecified` means absent; unknown numeric discriminators are invalid. |
| Options | `options` can specify `priority`, `time_to_live`, `collapse_key`, and `dedup_id`. TTL uses a JSON `TimeSpan` string. | `Options` is an optional message with nullable `Priority` and a `google.protobuf.Duration`-shaped TTL. |
| Response | HTTP `200` with `results`. | A unary `SendPushResult` with `Outcomes`. |

An absent target becomes broadcast. A selected `recipient`, `channel`, `topic`, or `custom` target requires `subject`, `channel`, `topic`, or `custom_kind`, respectively. Unknown kinds and blank selected fields are invalid. Omitted options or priority use `Normal`; explicit `Low` stays `Low`. The handler preserves nested JSON and forwards metadata. A request-level success carries per-transport outcomes, including failures and skips, rather than an all-or-nothing delivery guarantee.

HTTP accepts a TTL string like `"00:00:30"`. The gRPC TTL conversion accepts the full signed .NET `TimeSpan` range at 100 ns precision. It rejects sub-tick values, nanoseconds outside ±999,999,999, conflicting signs, and overflow. Repeated duration submessages merge raw fields before final validation: subsequent scalar values replace preceding ones, including explicit zero. Clients using [`google.protobuf.Duration`](https://github.com/protocolbuffers/protobuf/blob/main/src/google/protobuf/duration.proto) validators should stay within its narrower ±10,000-year range and use tick-aligned values. See [protobuf embedded-message merging](https://protobuf.dev/programming-guides/encoding/#last-one-wins).

## Extension points

Replace `IPushOwnerResolver` to translate identity claims to the owner addresses used by your transports. Opt-in permission advisors support application access providers, permission resolution, and claim matching; see [Security](../security.md). Apply provider-specific eligibility rules before accepting endpoint data or use [dispatch advisors](dispatch.md#extension-points) to gate delivery itself.

## Standards and caveats

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-127](https://google.aip.dev/127): publish an annotated HTTP binding for each RPC and use its JSON representation | **Not implemented:** independent MVC routes and JSON models; Delete binds a body, which the AIP forbids for transcoded DELETE. | **Not implemented:** the mapped descriptor does not declare `google.api.http` bindings. |
| [AIP-136](https://google.aip.dev/136): custom side-effecting method convention | **Partial:** Send is `POST` with the matching `:send` suffix, but has no annotated body binding. | **Partial:** the method has no `Async` suffix, but uses `Send` rather than a verb plus noun and does not use the recommended request/response message names. |
| [AIP-211](https://google.aip.dev/211): authorize before request validation | **Partial:** enabled dispatcher checks precede handler validation and reads; MVC binding may reject input first. | **Partial:** enabled checks precede handler validation and reads; deserialization and Send JSON or duration rejection can occur first. |
| [AIP-147](https://google.aip.dev/147): omit stored endpoint credentials from subscription responses | **Enforced:** Create/List project a credential-free view. | **Enforced:** Create/List project a credential-free view. |
| AIP-147: indicate presence of optional sensitive data without revealing it | **Not implemented:** the view has no presence flag or obfuscated value for optional metadata. | **Not implemented:** the view has neither field. |
| [AIP-158](https://google.aip.dev/158): paginate collections | **Not implemented:** List takes only a provider filter. | **Not implemented:** List has no page size or continuation token. |
| [AIP-164](https://google.aip.dev/164): soft delete and recovery | **Partial:** the default repository hides removed rows from List; Delete returns no resource, the view lacks delete/purge times, and a matching Create restores the row instead of a named Undelete method. A missing address is accepted. | **Partial:** List also omits removed rows; Delete returns an empty message, the view lacks delete/purge times, and Create is the only restore path. A missing address is accepted. |
| [AIP-142](https://google.aip.dev/142): common duration type for TTL | **Partial:** `TimeSpan` JSON is not the protobuf Duration JSON representation. | **Partial:** the advertised Duration field has a wider range and coarser precision than the protobuf standard. |
| [AIP-193](https://google.aip.dev/193): structured errors | **Partial:** exceptions mapped by the shared middleware get the structured error body; host authentication and MVC failures can take other paths. Send outcomes are application result entries, not per-transport `google.rpc.Status` values. | **Partial:** the shared interceptor maps application exceptions to canonical status with details; early server failures can bypass it. Send outcomes are application result entries, not per-transport status messages. |

## See also

- [Push overview](overview.md)
- [Subscriptions](subscriptions.md)
- [Dispatch and Web Push delivery](dispatch.md)
- [Transport surfaces](../transport-surfaces.md)
