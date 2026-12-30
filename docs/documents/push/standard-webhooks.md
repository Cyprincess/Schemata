# Standard Webhooks

`Schemata.Push.StandardWebhooks` is an outbound HTTP provider for [Standard Webhooks 1.0.0](https://github.com/standard-webhooks/standard-webhooks/blob/d897a9ffdcbb694d8b7fcfbbe18aba43fe0dbddf/spec/standard-webhooks.md) and the optional [Webhook Endpoint Verification (WEV)](https://github.com/standard-webhooks/standard-webhooks/blob/d897a9ffdcbb694d8b7fcfbbe18aba43fe0dbddf/spec/extensions/endpoint-verification.md) extension (pinned to commit `d897a9ffdcbb694d8b7fcfbbe18aba43fe0dbddf`).

Submit one business notification through Push. The provider constructs and signs the HTTP POST when Push selects an enrolled `standard-webhooks` binding. Standard Webhooks and CloudEvents HTTP Web Hooks use separate wire protocols. Send requests take business input; registration supplies the address, endpoint identifier and credentials.

## Where the code lives

- `src/Schemata.Push.StandardWebhooks/StandardWebhooksBuilder.cs`, `Extensions/StandardWebhooksBuilderExtensions.cs`, and `Features/`: ordered feature registration (`Order`, never middleware `Priority`).
- `src/Schemata.Push.StandardWebhooks/IStandardWebhookKeys.cs`, `StandardWebhookSigning.cs`, and `StandardWebhookRequest.cs`: signing capabilities (`v1` HMAC-SHA256 and `v2a` pure Ed25519), optional rotation, and signed POST construction.
- `src/Schemata.Push.StandardWebhooks/StandardWebhookJson.cs`, `StandardWebhookDeliveryPolicy.cs`, and `StandardWebhookTransport.cs`: JSON projection, outbound admission, and HTTP response classification.
- `src/Schemata.Push.StandardWebhooks/StandardWebhookChallenge.cs` and `StandardWebhookVerification.cs`: WEV challenge construction and proof interpretation. Push owns [verification state](subscriptions.md#address-version-and-persistence) and the scheduled job.

## Explicit activation and application DI

Base activation registers the keyed transport, enrollment validation, and request signing services. Select a signing scheme and any additional capabilities in the host configuration:

```csharp
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
builder.UseSchemata(schema => {
    schema.UsePush()
          .AddStandardWebhooks()
          .UseAsymmetricSigning()
          .UseEndpointVerification();
});
```

Optional builder features on `StandardWebhooksBuilder`:

| Method | Capability |
| --- | --- |
| `UseSymmetricSigning()` | Installs `v1` HMAC-SHA256 signing (`IStandardWebhookV1Key` / `StandardWebhookHmacKey`). |
| `UseAsymmetricSigning()` | Installs `v2a` pure Ed25519 signing (`IStandardWebhookV2aKey`; `v1a` is not supported). |
| `UseRotation()` | Allows non-empty `Overlap` keys. Without it, non-empty overlap rejects rather than downgrading. |
| `UseRecommendedJson()` | Projects business event metadata and JSON data into the `type`, `timestamp`, and `data` fields at delivery. |
| `UseEndpointVerification()` | Requires a verified managed subscription for business sends. |
| `UsePeriodicVerification(PushVerificationPolicy)` | Sets the cadence and retry budget for WEV rechecks. Enable endpoint verification separately. |

Enable [business retries](dispatch.md#enable-automatic-retries) on the Push builder. Standard Webhooks supplies the send result and any `Retry-After` lower bound; verification rechecks use their own policy.

Enroll the listener with Push. Use its HTTPS address as protected binding material and a non-sensitive `ProviderKey` as the protocol endpoint ID. For symmetric signing, store the encoded current key under `whsec` and optional active overlap keys under `whsec.1`, `whsec.2`, and subsequent 1-based suffixes. With `UseRotation()`, the provider emits those overlap signatures in that order. An explicitly registered `IStandardWebhookKeys` instead retrieves per-binding signing capabilities from an external source, including asymmetric signers.

`IStandardWebhookPauseObserver` is an optional notification when verification commits a transition from verified to paused.

A missing key, an unconfigured signing scheme or an invalid key selection prevents the POST. A registered [application signer](dispatch.md#outbound-http-transport-policy) adds headers alongside the mandatory protocol signature.

## Business content, IDs, and byte fidelity

- **Default body:** the provider signs and sends the business content bytes with their valid HTTP media type, preserving whitespace and binary data.
- **Recommended JSON:** `UseRecommendedJson()` reads the built-in `push.json.v1` contract with `application/json`. Supply the business `Topic` on the target and `OccurredAt` on the notification. The provider projects them to `type` (non-empty single-line event type) and ISO 8601 `timestamp`, then writes the parsed business JSON as `data`. `{}` and JSON `null` are valid data; malformed JSON or missing event metadata rejects before signing. The same projected bytes go to the signer and to the POST.
- **Producer identifiers:** `webhook-id` comes from `PushDelivery.NotificationId` and stays identical across retries, multiple targets, and manual replays. Protocol message and endpoint IDs must be 1–128 ASCII letters, digits, `_`, or `-` (periods and control characters are rejected). Business events must not use the reserved `wev_` prefix, which WEV generates independently (`wev_<guid>`).
- **Distinct endpoint identities:** The application assigns a unique, immutable `EndpointId` to each registration identity even when two registrations share the same target URI. `EndpointId` is delivered to the receiver alongside any `whpk_` public key through the application's trusted channel and is never transmitted in outbound webhook headers.
- **Timing and expiration:** `webhook-timestamp` contains integer Unix seconds. After an HTTP slot opens, the provider checks the exact binding and signs again if the timestamp or protected key material changed. Expiration prevents the POST. Retries preserve the notification ID and original business input, but sign each attempt with the active key set and sending time.

## Signing keys, rotation, and trust boundaries

- **Symmetric (`v1`):** Supply an independent 24–64-byte random secret per endpoint (`whsec_` wraps raw bytes in Base64). `StandardWebhookHmacKey` copies and zeroes its secret on disposal, or applications can implement `IStandardWebhookV1Key` / `IStandardWebhookV1VerificationKey` directly over an HSM or KMS without exporting key material.
- **Asymmetric (`v2a`):** `StandardWebhookSigning` computes the raw 32-byte SHA-256 digest of `<endpoint_id>.<msg_id>.<timestamp>.<raw_body>` once per attempt and delegates pure Ed25519 signing (never Ed25519ph) to the application's `IStandardWebhookV2aKey` KMS/signer. Production framework code imports no private keys and adds no third-party cryptography dependency.
- **Rotation and revocation:** Rotate credentials through the [Push subscription](subscriptions.md#ipushsubscriptionmanager). With `UseRotation()`, active `Overlap` keys (same or mixed schemes) are emitted after `Current`, separated by single spaces. Removing a key from the active set prevents its use on subsequent attempts; in-flight requests cannot be recalled.
- **Signatures vs. confidentiality and replay:** Signatures establish origin and byte integrity only. They do not encrypt payloads or prove downstream business processing. Receivers remain responsible for verifying signatures against trusted keys, enforcing timestamp tolerances, and deduplicating by `webhook-id`.

## Delivery outcomes, retries, and egress control

Outbound POSTs use [Push HTTP egress policy](dispatch.md#outbound-http-transport-policy). If a response body exceeds its limit or reading stops after headers arrive, the provider classifies the preserved status and unparsed headers. A timeout or disconnect before headers yields an attempted `Unknown`. Caller cancellation propagates without authorizing a retry; an observed `410` still allows bounded, version-conditional retirement.

A logical audience expansion failure stops execution before any per-target outcome. A read failure while preparing or rechecking a selected target produces a no-send rejection for that target. Caller cancellation propagates.

| Observation | Status | Attempt consumed | Retryable via `IPushRetryPolicy` |
| --- | --- | --- | --- |
| Preflight version mismatch / `Retired` | `PushNotSent(Revoked)` | No | No |
| Preflight WEV `Pending`/`Paused` | `PushNotSent(Skipped)` | No | No |
| Preflight active `NotBefore` window | `PushNotSent(TransientFailure, RetryAt)` | No | No (earliest-time hint only) |
| Expiration before the POST | `PushNotSent(Expired)` | No | No |
| Egress denial (`PushDestinationDeniedException`) | `PushNotSent(Rejected, "destination-denied")` | No | No |
| HTTP `2xx` | `Accepted` | Yes | No |
| HTTP `410` | `Revoked` (attempts to retire only the version that sent the POST) | Yes | No |
| HTTP `429`, `502`, `504` | `TransientFailure` (`endpoint-throttled`, `Retry-After` lower bound) | Yes | Yes (scheduled runs only) |
| HTTP `408`, `500`, `503` | `TransientFailure` (`remote-temporary-failure`, `Retry-After` lower bound) | Yes | Yes (scheduled runs only) |
| HTTP `3xx` or other `4xx`/`5xx` (e.g. `501`, `505`) | `Rejected` | Yes | No |
| Timeout or disconnect before response headers | `Unknown` | Yes | **Never** |

- **Authorization boundaries:** The application independently authorizes registration, manual verification, sending, retirement, and manual replay. Changing a destination address, owner, or provider must rotate `PushEndpoint.Version` so an in-flight delivery or stale `410` never redirects or retires a replacement version.
- **Alerting, history, and replay:** The framework maintains no delivery ledger, outbox, or backlog table. Use [shared Push filtering and outcome observation](dispatch.md#extension-points) for deliveries and `IStandardWebhookPauseObserver` for WEV pause transitions. To support replay, retain the business input during a pause and submit it explicitly with the original event ID and exact endpoint version.

## WEV endpoint verification and periodic rechecks

Call `StandardWebhookVerification.VerifyAsync` in an authorized scope for manual verification. When verification is enabled, business delivery skips bindings that are pending or paused. Push stores permission and revision on the managed binding; rotating credentials or replacing a binding invalidates earlier proofs. An external `IStandardWebhookKeys` implementation assigns a new key-set revision when the active keys change. Business delivery checks that the current external revision has a committed proof.

- Each verification POST carries a fresh `wev_` message ID, a random 32-byte Base64 `webhook-challenge` header, and an empty `application/octet-stream` body signed like any other attempt. It uses the shared HTTP timeout and has no business delivery deadline.
- Only an HTTP `2xx` response containing a single exact `webhook-challenge-response` header matching a currently active key succeeds. The comparison uses the complete, unparsed header value in constant time and does not depend on the response body. `v2a` WEV derives from the public key and endpoint ID, proving registration alignment rather than private-key possession or per-message verification.
- A failed or timed-out exchange for a verified endpoint can atomically commit `Paused` and notify `IStandardWebhookPauseObserver` once. A local preparation or admission failure cannot pause the endpoint. A `410` can retire only the current verification claim; a late response for a superseded claim or external key revision is stale. A conditional settlement retry rechecks the external key revision before applying the response. Caller cancellation propagates without scheduling another check. An observed failure response can still settle under the independent settlement timeout if its binding, claim, and external keys are current.
- After obtaining a committed verification revision, call `PushVerificationScheduler.ScheduleAsync` to schedule the first periodic check. `VerifyPushSubscriptionJob` uses its effective registered key for initial and follow-up executions; the default is `schemata.push.verify`. Cancel an execution by its operation name.
- Only the first running claim can send a challenge, and one execution can claim each verification revision. A conflict-time key recheck has an earlier deadline than settlement, leaving time to save a deferral if the lookup times out. The binding retains its permission when verification is deferred. Follow-ups respect the configured budget and any valid `Retry-After` lower bound, including when key revalidation defers a matching proof or a `410` response. Proof derivation failures also preserve the response's lower bound. A missing scheduler reports `scheduler-not-installed`. A stale or retired binding stops the chain, and an ambiguous scheduling response does not cause an inline check.

## Protocol scope

| Requirement | Outbound HTTP | Push control HTTP | Push control gRPC |
| --- | --- | --- | --- |
| Signed POST with stable message ID and current sending time | **Enforced** with an installed signing scheme and valid keys. | **Not applicable** | **Not applicable** |
| Recommended JSON envelope | **Enforced** when `UseRecommendedJson()` is selected; otherwise body structure is an **Application responsibility**. | **Not applicable** | **Not applicable** |
| Endpoint verification challenge and matching response | **Enforced** when WEV is enabled on a managed subscription. | **Not applicable** | **Not applicable** |
| Endpoint authorization, key distribution and paused-event retention | **Application responsibility**; Push applies conditional state changes to the authorized binding. | **Not applicable** | **Not applicable** |
## See also

- [Push overview](overview.md)
- [Push dispatch](dispatch.md)
- [Push subscriptions](subscriptions.md)
- [Scheduling overview](../scheduling/overview.md)
