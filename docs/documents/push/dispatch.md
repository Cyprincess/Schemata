# Push dispatch

Immediate sends run through the messaging dispatcher and await delivery attempts. The optional Scheduling bridge persists a send for a later attempt.

## Where the code lives

- `src/Schemata.Push.Foundation/DefaultPushService.cs`, `Commands/SendPushRequest.cs`, and `Handlers/SendPushHandler.cs`: immediate dispatch.
- `src/Schemata.Push.Scheduling/Handlers/SchedulePushHandler.cs` and `Runtime/PushDispatchJob.cs`: deferred dispatch and execution output.
- `src/Schemata.Push.WebPush/WebPushTransport.cs`, `WebPushOptions.cs`, and `WebPushEncryption.cs`: browser push provider.

## Fan-out

Enumerating `IPushService.SendAsync` dispatches one `SendPushRequest`. `SendPushHandler` resolves all `IPushTransport` registrations and starts each attempt with the same context. It collects results in observed completion order; ties have no ordering guarantee. `SendAsync` yields the completed batch, so a caller cannot observe a fast transport while another is still running.

A transport returns `Skipped` for a target it does not handle. Exceptions from `TrySendAsync`, including cancellation thrown by a transport, become `Failed` outcomes containing the exception message. Errors outside the transport call, such as a failed service resolution or a throwing dispatch advisor, are not converted into per-transport results.

The target is a `RecipientTarget` (owner address), `ChannelTarget`, `TopicTarget`, `BroadcastTarget`, or `CustomTarget`. The runtime neither resolves memberships nor selects a provider from the target. Transports interpret the message, target, options, and metadata. The `DedupId` option does not deduplicate sends in the shared handler.

## Scheduled delivery

`IScheduledPushService.ScheduleSendAsync` serializes the `PushContext` and triggers the one-shot job keyed `schemata.push.send`. The optional `at` becomes the execution's due time. The returned `Operation` projects the saved execution, using its stored `CanonicalName` for polling. Restart recovery requires a durable execution store, and the default repository store requires the application's execution naming advisor.

The job deserializes the context and dispatches `SendPushRequest` directly. `PushContext.Subject` populates execution metadata; it does not replace `RecipientTarget.Subject` or grant permission. The job records the serialized transport results in execution output. A completed job can contain failed transport outcomes; it does not retry them. Plan for a separate delivery attempt if the application needs redelivery, and keep payloads suitable for storage.

## Web Push delivery

`AddWebPush()` registers a named HTTP client and `WebPushTransport`. Set `WebPushOptions.VapidPublicKey` and `VapidPrivateKey` to a matching, base64url-encoded P-256 signing pair (uncompressed public point and private scalar). Store the private key outside source control. `Subject` is optional contact information; use a `mailto:` or `https:` URI. The token lifetime defaults to 12 hours and must be greater than zero and at most 24 hours.

The provider handles `RecipientTarget` only. Store a subscription with provider `webpush`, the browser-issued endpoint in `ProviderKey`, and the base64url-encoded `p256dh` and `auth` values in `Metadata`. The transport validates VAPID options before reading these rows, then attempts endpoints sequentially. It sends byte arrays as supplied, direct strings as UTF-8, JSON elements as JSON text (including quotes for JSON strings), and other objects as serialized JSON.

These requirements apply to the provider's outbound HTTP requests. For the inbound Push control HTTP and gRPC APIs, the Web Push protocol requirements are **Not applicable**: neither API is a browser-facing push service.

| Outbound requirement | Provider behavior |
| --- | --- |
| [RFC 8030 §5 and §8](https://www.rfc-editor.org/rfc/rfc8030.html#section-5): POST to the push resource over TLS | **Enforced** by default: endpoints must be absolute HTTPS URLs. `AllowHttpEndpoints` explicitly permits plain HTTP and relaxes the TLS requirement. |
| [RFC 8030 §5.2](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.2): include a nonnegative integer `TTL` | **Enforced:** defaults to 28 days, rejects negative durations, and truncates nonnegative fractional seconds to whole seconds. |
| [RFC 8030 §§5.3–5.4](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.3): optional urgency and replacement headers | **Enforced** when emitted. `Low`, `Normal`, `High`, and `Urgent` map to `low`, `normal`, `high`, and `high`. `CollapseKey` supplies `Topic` when nonempty; it must use the URL-safe base64 alphabet and be at most 32 characters. This header does not address a `TopicTarget`. |
| [RFC 8291 §§3–4](https://www.rfc-editor.org/rfc/rfc8291.html#section-3) and [RFC 8188 §2](https://www.rfc-editor.org/rfc/rfc8188.html#section-2): encrypt the payload as one `aes128gcm` record | **Enforced:** fresh P-256 key exchange and salt per endpoint; a 16-byte subscription auth secret; one final record. The provider caps plaintext at 3,993 bytes to fit a 4,096-byte encrypted body. |
| [RFC 8292 §§2–3](https://www.rfc-editor.org/rfc/rfc8292.html#section-2): sign VAPID authentication independently of encryption | **Enforced:** sends ES256 `vapid t=..., k=...` credentials using a different key from the ephemeral encryption key and bounds the token lifetime to 24 hours. |
| RFC 8292 §2: use the Unicode serialization of the endpoint origin as the token audience | **Partial:** uses the URI authority, with no explicit [RFC 6454 §6.1](https://www.rfc-editor.org/rfc/rfc6454.html#section-6.1) conversion of internationalized domain labels. |
| RFC 8292 §2.1: use a contact URI when providing `sub` | **Application responsibility:** a nonblank `Subject` is sent without validating its scheme. |
| [RFC 8291 §2.1](https://www.rfc-editor.org/rfc/rfc8291.html#section-2.1) and [RFC 8292 §4](https://www.rfc-editor.org/rfc/rfc8292.html#section-4): exchange browser subscription data securely and use the matching key for restricted subscriptions | **Application responsibility:** acquire the subscription with the appropriate public signing key and exchange its data over an authenticated, confidential channel. |
| [RFC 8030 §5.1](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.1): optional delivery receipts | **Not implemented:** `Sent` reflects an HTTP success from the push service, not user-agent acknowledgement. |

Web Push reports one result for the whole provider: a valid send with no matching endpoints is `Skipped`; all successful responses are `Sent`; all `404` or `410` responses are `Expired`; failures or mixed outcomes are `Failed`. `Expired` does not remove a stored subscription. There is no provider retry queue or delivery ledger.

## Extension points

Register a scoped `IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>` through `TryAddEnumerable` to inspect or gate any immediate or scheduled send. Return an empty array without calling the continuation to stop delivery. The [Push notifications recipe](../../cookbook/push-notifications.md) shows placement and registration.

## Caveats

Treat endpoint addresses and subscription metadata as credentials. Web Push checks the URL scheme, not whether the host is an approved push service. Control which endpoints your application accepts and restrict outbound network access for the `Schemata.Push.WebPush` named client. Review the fields returned by delivery transports: control results project their address, provider reference, and error text without additional redaction.

## See also

- [Push overview](overview.md)
- [Control plane](control-plane.md)
- [Subscriptions](subscriptions.md)
- [Scheduling persistence](../scheduling/persistence.md)
