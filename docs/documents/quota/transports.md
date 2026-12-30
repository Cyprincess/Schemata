# Quota transports

HTTP and gRPC expose explicit reserve, commit, release, and ledger calls. The remote adapters share the accounting runtime but cannot enlist in a caller's unit of work.

## Where the code lives

- `src/Schemata.Quota.Http/Controllers/QuotaController.cs` and `Models/QuotaControlModels.cs`: JSON binding and responses.
- `src/Schemata.Quota.Grpc/QuotaGrpcMethodProvider.cs`, `QuotaGrpcModel.cs`, `QuotaGrpcService.cs`, and `Wire/QuotaControlWire.cs`: RPC binding, marshalling, and responses.
- `src/Schemata.Quota.Foundation/QuotaAuthorizationRegistration.cs`, `Handlers/QuotaControlHandler.cs`, and `Runtime/PrincipalQuotaSubjectResolver.cs`: permission advisors and accounting boundaries.
- `src/Schemata.Transport.Http/Extensions/ApplicationBuilderExtensions.cs` and `src/Schemata.Transport.Grpc/Proto/RpcStatusBuilder.cs`: exception mapping.

## Activation and trust boundary

Activate `UseQuotaAccounting().MapHttp()` and/or `MapGrpc()` with the chosen adapter packages. Configure the host's authentication handler and the framework permission matcher (`schema.UseAuthentication(...)` and `schema.UseSecurity(...)`). Call `WithAuthentication().WithAuthorization()` on the Quota builder to enable both dispatcher checks. Passing a named scheme to `WithAuthentication` also applies an authenticated-user requirement for that scheme at the HTTP controller or gRPC endpoint. Mapping alone does not enable these checks.

Both adapters attach the host principal and dispatch the shared control requests. `QuotaControlHandler` obtains scope from the host's `IQuotaScopeResolver`; missing or blank scope produces `FAILED_PRECONDITION`. The wire request models contain no scope selector. The default `IQuotaSubjectResolver` searches authenticated identities for a nonblank `sub`, then for a name identifier. An optional `requested_subject` must exactly match the resolved subject unless the application replaces the resolver to permit delegation.

Commit and release bind the supplied reservation UID to the resolved scope and subject. A nonexistent or out-of-boundary UID produces `NOT_FOUND`. Local trusted accounting calls do not pass through these permission advisors.

To opt in to remote policy admission, call `services.AddQuotaPolicy(metric, policy)` for each
allowed definition before serving requests; conflicting definitions for the same
`(Name, Version, Metric)` fail at registration. Either transport then rejects a Reserve charge
with `PERMISSION_DENIED` in the request pipeline unless its full definition matches the registered
policy for the metric, name, and version. By default, remote requests accept caller-supplied policy
definitions. Direct `IQuotaAccounting` calls are unaffected; account fingerprint checks still apply.

## Operations

The gRPC service is `schemata.quota.v1.QuotaControl`. With reflection enabled, the mapped methods are described from the same `QuotaGrpcModel` that backs server marshalling.

| Operation | HTTP | gRPC | Default permission |
| --- | --- | --- | --- |
| Reserve | `POST /v1/quota:reserve` | `Reserve` | `quota.reserve` |
| Commit | `POST /v1/quota:commit` | `Commit` | `quota.commit` |
| Release | `POST /v1/quota:release` | `Release` | `quota.release` |
| List ledger | `GET /v1/quota/ledger` | `ListLedger` | `quota.ledger` |

Reserve takes `operation_id`, `charges`, an optional `expires_at`, and optional `requested_subject`. Each charge includes the metric, amount, and full policy. Commit and release take a `reservation_uid` and optional `requested_subject`. Successful writes return the reservation UID, scope, subject, operation ID, state, expiration, and account views. These calls own their serializable transactions and follow the [accounting replay and settlement rules](accounting.md).

HTTP uses Schemata JSON: snake_case property names, kebab-case enum strings, decimal numbers for `available`, and `TimeSpan` strings for periods. The gRPC model parses the reservation UID from a string and uses the [Level300 protobuf conventions](https://github.com/protobuf-net/protobuf-net/blob/3.4.52/docs/compatibilitylevel.md): timestamps for date/time fields, Durations for periods and retry intervals, and a decimal string for `Available`.

List accepts an optional `metric` and `requested_subject`. The page size defaults to 100; a supplied value reaching accounting must be between 1 and 200. Continue after the last entry with `after_uid` and its `after_create_time`; if that entry has no timestamp, send its UID alone. A timestamp requires a UID. The server returns `entries`, without a next-page token, so the caller constructs the next cursor from the last row.

## Errors and retry guidance

Quota exhaustion reports `RESOURCE_EXHAUSTED` with rejected metric violations. HTTP maps the exception to `429`; the first valid retry delay becomes decimal `Retry-After` seconds rounded up, without `Int32` truncation. See [Error model](../core/error-model.md#http-transport) for omission rules.

The gRPC interceptor packs `google.rpc.QuotaFailure` and representable `google.rpc.RetryInfo` into `google.rpc.Status`. A capacity error is not a reservation view and has no reservation UID to settle. Retry guidance gives a delay, not permission to repeat an operation whose commit outcome is unknown.

## Extension points

Replace `IQuotaSubjectResolver` to allow only specifically authorized delegations. With authorization enabled, Quota
registers the default permissions listed above. Use the [Security extension points](../security.md#extension-points)
to customize who may submit a charge, settle a reservation, or read ledger entries.

## Caveats

Without the opt-in policy admission described above, Reserve uses caller-supplied policy definitions.
The operation permission alone does not approve the definitions. Use `AddQuotaPolicy` to restrict
remote callers to host-approved definitions, or enforce a suitable policy at the application boundary.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-127](https://google.aip.dev/127): publish an annotated HTTP binding for each RPC and use its JSON representation | **Not implemented:** the separate MVC adapter binds Schemata JSON rather than transcoding the RPC. | **Not implemented:** the mapped descriptor does not declare `google.api.http` bindings. |
| [AIP-136](https://google.aip.dev/136): custom side-effecting method convention | **Partial:** mutations use POST and colon verbs, but Commit and Release select a reservation UID in the body instead of a named reservation in the path. | **Partial:** mutation RPC names are verbs only, and Commit and Release share a command containing a UID rather than a resource `name`. |
| [AIP-211](https://google.aip.dev/211): authorization before validation and resource lookups | **Partial:** enabled dispatcher advisors precede accounting; MVC binding and invalid cursor-pair handling can reject first. | **Partial:** enabled dispatcher advisors precede accounting; cursor and settlement UID parsing can reject first. |
| AIP-211: distinguish authorization denial from absence | **Partial:** the enabled permission advisor returns `403`, but settlement deliberately returns `404` for another subject or scope's reservation as well as an absent one. | **Partial:** permission denial is `PERMISSION_DENIED`; the same out-of-boundary settlement produces `NOT_FOUND`. |
| [AIP-142](https://google.aip.dev/142): use common timestamp and duration fields | **Partial:** uses date/time strings, but a period is a .NET `TimeSpan` string rather than ProtoJSON Duration. | **Partial:** the model emits protobuf well-known field types, but maps them to .NET time types and uses `ExpiresAt` rather than an `_time` name for the reserve deadline. |
| [AIP-193](https://google.aip.dev/193): canonical structured errors | **Partial:** mapped exceptions use a structured JSON body, including quota details on exhaustion. Host authentication and binding can reject outside the mapper. | **Partial:** mapped exceptions use canonical codes and `google.rpc.Status` details. Failures before service invocation can bypass the interceptor. |
| [AIP-155](https://google.aip.dev/155): optional request identification with safe replay | **Partial:** Reserve requires `operation_id` as an accounting key; a matching replay does not recharge but returns current state. There is no optional `request_id` field. | **Partial:** Reserve requires the same accounting key and has the same replay behavior, without an optional request identifier. |
| [AIP-158](https://google.aip.dev/158): bounded, non-streaming results with opaque page tokens and default size for zero | **Partial:** Ledger is bounded, but uses an explicit cursor. An explicit `page_size=0` is invalid and values above 200 are rejected. | **Partial:** Ledger is unary and bounded with an explicit cursor. Absent size uses 100; a zero encoded on the wire is not a valid size. The supplied CLR serializer omits zero. |
| RFC 9110 §10.2.3: `Retry-After` delay-seconds format | **Enforced** when a mapped exception includes `RetryInfoDetail`: the header value is a nonnegative integer. | **Not applicable:** retry guidance uses a gRPC status detail, not an HTTP `Retry-After` header. |

## See also

- [Quota overview](overview.md)
- [Accounting lifecycle](accounting.md)
- [Quota algorithms](algorithms.md)
- [Transport surfaces](../transport-surfaces.md)
