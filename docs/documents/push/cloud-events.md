# CloudEvents delivery

Push projects a business notification into one CloudEvent per eligible CloudEvents binding. It reads the destination from the exact managed subscription selected for the attempt. Push also owns per-target policy and observation, the deadline, and the scheduling of eligible retries.

| Package | Activation | Responsibility |
| --- | --- | --- |
| `Schemata.Push.CloudEvents` | `AddCloudEvents()`; enable HTTP with `.UseHttp()` and HTTP Web Hooks separately with `.UseHttpWebHooks()` | `CloudEventsTransport` selects a binding; `CloudEventProjection` and `JsonCloudEventFormat` provide the shared model and encoding. `Http/` creates structured or binary POSTs, and `Http/WebHooks/` adds consent, access tokens, and shared pause or retirement for Web Hooks destinations. |
| `Schemata.Push.CloudEvents.Nats` | `.UseNats()` | `NatsCloudEventBinding` and `NatsPublisher` issue one structured JSON publish on an application-owned Core NATS connection. |

The core package ships with its HTTP bindings and needs an enabled binding to transmit. The HTTP bindings work without the NATS package. CloudEvents HTTP Web Hooks and [Standard Webhooks](standard-webhooks.md) are independent protocols. An audience can contain subscriptions for both providers; each provider projects the same business input into its own contract.

## Send one HTTP event

Install `AddCloudEvents().UseHttp()` on the Push builder. Pass the canonical subscription name and binding version from [Push enrollment](subscriptions.md) as `receiver`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;

static ValueTask<PushResult> SendPaymentAsync(IPushService push, SubscriptionRef receiver, CancellationToken ct) =>
    push.SendAsync(new PushNotification(
        "payment-17",
        PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"amount\":19}"u8),
        new FixedTarget([receiver], "payment.authorized"),
        new PushOptions { TimeToLive = TimeSpan.FromMinutes(2) },
        Subject: "payments/payment-17", Source: "/billing",
        OccurredAt: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero)), ct);
```

Enroll the HTTPS address with `cloudevents.binding = http`. Set `cloudevents.mode` to `structured` (the default) or `binary`. The optional `cloudevents.extensions` entry is a comma-separated, case-sensitive allowlist. The shared HTTP client authorizes the effective request and resolved address. An accepted result reports the HTTP receiver's response, not completion of its business processing.

## Context, data and eligibility

The default projection uses the notification ID, source and target's business topic for `id`, `source` and `type`. Missing `type` rejects that target; siblings using other protocols retain their own outcomes. The projection writes optional subject and occurrence time and uses the effective payload media type for `datacontenttype`. Retries keep the original business values. A scoped `CloudEventProjection` can supply a missing source or type, add extension attributes, or represent an event without data. It must preserve business context already supplied by the notification. Push validates the whole event before applying the extension allowlist. CloudEvents supplies no default message signer; HTTP hosts can register an [application signer](dispatch.md#outbound-http-transport-policy).

Structured JSON preserves explicit JSON `null`, empty binary data (`data_base64: ""`), and the absence of both data members as distinct cases. JSON subtypes `json` and `+json` use native JSON data; the original UTF-8 value does not round-trip through a floating-point number. `text/*` outside JSON is decoded strictly using its declared charset or UTF-8. Other default content is represented as binary. HTTP binary mode puts the data bytes in the POST body, the media type in `Content-Type`, and the other context attributes in escaped `ce-*` headers. An explicitly declared media type can accompany an empty body. Structured HTTP sends `application/cloudevents+json`.

A missing destination configuration, a stale endpoint version, an unregistered binding or invalid event mapping produces a per-target no-send result. Push does not switch protocols to recover from that result. The shared client rechecks the original deadline after waiting for an HTTP slot and before sending. If the deadline elapsed, the result is expired with no delivery attempt. Use Push delivery advisors to filter business notifications and outcome observers to receive each target's result.

For a retry-eligible HTTP response with a valid `Retry-After`, Push takes the later of that bound and the configured retry policy; a time at or past the original deadline prevents retry submission. An invalid explicit bound prevents automatic retry. An oversized or interrupted response body does not erase status and headers already received. An interruption before headers with no caller cancellation leaves the delivery outcome unknown. See [delivery and scheduling](dispatch.md) for the common retry and observation rules.

## HTTP Web Hooks consent

`UseHttpWebHooks()` installs the binding. Enroll the authorized address with `cloudevents.binding = http-webhooks`, its sender DNS name in `cloudevents.origin`, and the optional `cloudevents.consent` (`first-send` by default, `registration`, or `approved`) and `cloudevents.requested_rate` (requests per minute). Mode and extension metadata are shared with plain HTTP. Keep the POST credential in protected binding material as `authorization` (scheme and value) or `access_token` (value only). An explicitly registered `IWebHookCredentials` supplies an external token instead.

Push keeps consent, rate windows, and challenges on the managed subscription. For registration-time verification, call `WebHookConsent.VerifyAsync(endpoint)` in an authorized scope. For asynchronous consent, configure an HTTPS `WebHookConsentOptions.CallbackBaseUri` ending in `/` and pass the ticket from the application-owned callback route to `WebHookConsent.AcceptCallbackAsync`. A ticket is single-use and binds the owner, subscription version, origin, challenge revision, and expiration. An early callback is staged until an eligible OPTIONS response arrives. A callback without a rate uses the configured finite default. Administrative resume does not grant consent or clear protocol backoff.

To authorize a POST-only query credential, register the original URI with `AllowDestination(address, allowAppendedAccessToken: true)`. The POST preserves the configured query and appends exactly one escaped token, including when the original address ends in `?` or `&`. Enrollment rejects an address with an existing `access_token`. OPTIONS uses the original URI without the authorization header or token. OPTIONS and POST carry the same origin. First-send verification shares the delivery deadline; registration verification has no delivery deadline. POST requires a nonempty body and explicit `Content-Type`.

For first-send consent, the POST releases its slot before OPTIONS and reacquires capacity afterward. The admitted POST rechecks the exact binding and takes one allowance only when consent, pause, rate, credentials, and deadline allow the request. Local capacity exhaustion does not alter consent. A POST `410` can retire the admitted binding, and `429` records a transient pause using `Retry-After` or the destination's minimum rate window when `Retry-After` is absent or unparseable. Both updates require the binding material and consent revision admitted for that POST to remain current. Starting another OPTIONS challenge does not replace the consent revision; granting consent does. If caller cancellation interrupts the body, the observed response headers can still settle under a separate bounded token.

Push returns a rejection without a delivery attempt when the external credential source fails or supplies no token. After an application signer awaits, Push rechecks the token alongside the binding; a changed or withdrawn token stops the POST before it takes an allowance.

## NATS delivery

With `.UseNats()`, enroll the publish subject as the protected address with `cloudevents.binding = nats`. `cloudevents.connection` accepts a nonempty alias of at most 128 ASCII letters, digits, dots, underscores or hyphens. Configure the broker URL and credentials on the host's `INatsConnectionProvider`. The provider publishes UTF-8 structured JSON; client tracing can add NATS headers. It rechecks the binding and deadline before publishing. Missing connections, invalid subjects and local size rejection before enqueue produce no-send results. An unconfirmed Core publish produces `Unknown`, not a delivery receipt or an automatic resend signal.

## Protocol requirements

These statuses cover the outgoing provider. Push control HTTP and gRPC receive business notifications; neither receives a CloudEvents envelope or provides a CloudEvents receiver.

| Requirement | HTTP sender | NATS sender | gRPC |
| --- | --- | --- | --- |
| [CloudEvents 1.0.2 core attributes and types](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/spec.md#context-attributes) | Enforced for required attributes and typed values. Uniqueness of source plus ID is Application responsibility. | Same core projection and validation as HTTP. | Not applicable |
| Timestamp validation | Enforced for RFC 3339 timestamps supported by `DateTimeOffset`. | Same timestamp validation as HTTP. | Not applicable |
| [Structured JSON envelope and data mapping](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/formats/json-format.md#3-envelope) | Enforced in structured mode. | Enforced in the publish payload. | Not applicable |
| [Binary HTTP mapping](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/bindings/http-protocol-binding.md#31-binary-content-mode) | Enforced for binary POST requests. | Not applicable | Not applicable |
| [HTTP Web Hooks delivery and consent](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/http-webhook.md#4-abuse-protection) | Enforced in the optional binding; callback routing and credential distribution are Application responsibility. | Not applicable | Not applicable |
| [Structured NATS message mapping](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/bindings/nats-protocol-binding.md#3-nats-message-mapping) | Not applicable | Enforced for the payload; connection and peer receipt are outside the sender's ownership. | Not applicable |

## See also

- [Push guide](../../guides/push.md)
- [Push delivery and retry](dispatch.md)
- [Standard Webhooks](standard-webhooks.md)
