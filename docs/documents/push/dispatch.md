# Push dispatch

`IPushService` provides one entry point for `Immediate`, `Queued`, and `Scheduled` delivery. Every submission validates its closed `PushContent`, freezes provider expiration deadlines, and either executes synchronously to return a per-endpoint `PushReport` or persists a durable Scheduling `Operation` when the host scheduler is installed.

## Where the code lives

- `src/Schemata.Push.Skeleton/Commands/SendPushRequest.cs`, `src/Schemata.Push.Foundation/DefaultPushService.cs`, and `Handlers/SendPushHandler.cs`: submission validation, deadline freezing, mode routing, and missing-scheduler fallback.
- `src/Schemata.Push.Foundation/Commands/DeliverPushRequest.cs`, `Handlers/DeliverPushHandler.cs`, and `PushDeliveryPlan.cs`: target expansion, version conflict checking, sequential per-endpoint execution, partial cancellation reporting, and per-target retry scheduling.
- `src/Schemata.Push.Foundation/Jobs/PushDispatchJob.cs`: durable one-shot job registered by `UsePush()` / `AddSchemataPush()` with default key `schemata.push.send`.
- `src/Schemata.Push.Foundation/Features/DeliveryBackoffFeature.cs` and `PushRetryPolicy.cs`: optional shared delivery backoff.
- `src/Schemata.Push.Foundation/PushDestinationPolicy.cs` and `PushHttpHandler.cs`: shared SSRF-hardened outbound HTTP handler (`SocketsHttpHandler`) for push providers.
- `src/Schemata.Push.WebPush/WebPushTransport.cs`, `WebPushRegistrationValidator.cs`, `WebPushLifetime.cs`, `IWebPushCredentials.cs`, `WebPushOptions.cs`, and `WebPushEncryption.cs`: browser Web Push provider.

## Delivery modes and scheduling

`IPushService` exposes `SendAsync` (`PushMode.Immediate`), `EnqueueAsync` (`PushMode.Queued`), and `ScheduleAsync` (`PushMode.Scheduled`), all returning `ValueTask<PushResult>`:

- `PushExecuted` (`Actual = Immediate`): delivery ran synchronously in the current call and returned a `PushReport` containing per-endpoint `DeliveryOutcome` entries and an aggregate `PushSummary` (`Unmatched`, `AllAccepted`, `PartialFailure`, `AllFailed`, or `Unknown`).
- `PushAccepted` (`Actual = Queued` or `Scheduled`): the host `IScheduler` durably accepted one `PushDispatchJob` execution and returned a Scheduling `Operation`. A Scheduling `Operation` tracks job acceptance and completion; the per-endpoint outcomes live inside the job execution's serialized `PushReport` output rather than in the outer operation status.

If `IScheduler` is absent in the execution scope, `EnqueueAsync` and `ScheduleAsync` fall back to immediate delivery, log one warning with `EventId` `PushConstants.SchedulerUnavailable` (`5001`), and return `PushExecuted` with `Requested` preserved, `Actual = PushMode.Immediate`, and `FallbackReason = "scheduler_unavailable"`. **Future scheduled requests may send early** in this case. With Scheduling installed, submission errors propagate without immediate delivery. If a reply is lost, an execution may already exist; the submission error does not establish that nothing was sent. Queued work may already be running by the time the accepted response reaches the caller. Scheduled work becomes eligible at `At`.

`PushNotification.Subject` populates `JobContext.Subject` and `Operation.Metadata.Subject` for scheduled executions; it does not replace `RecipientTarget.Subject` or grant permission.

Initial and retry jobs use the scheduler's effective key for `PushDispatchJob`. Push rejects a job policy with `MaxAttempts > 1`. An unstaged reclaim reports an unknown execution outcome without sending again. If Scheduling already stored a settlement, it resumes settlement without rerunning the job. Each business retry has a new execution with its own first claim; the per-delivery `Attempt` advances separately.

## Content contracts, targets, and per-endpoint delivery

A `PushNotification` carries a business ID, content, audience, options, and optional resource `Subject`, `Source`, and `OccurredAt`. The content contract identifies how to read the bytes. The audience's `Topic` can describe what happened; each provider may use it or ignore it. CloudEvents uses it as `type` in its default projection. Standard Webhooks uses it in the recommended JSON envelope. Web Push takes the HTTP `Topic` replacement header from `CollapseKey`.

| Audience | First execution selects | Business topic |
| --- | --- | --- |
| `RecipientTarget` | Bindings whose owner is exactly the recipient. A group recipient does not imply its members. | Optional |
| `ChannelTarget` | Bindings explicitly joined to the named channel. Browser metadata does not confer membership. | Optional |
| `TopicTarget` | Bindings explicitly subscribed to the named topic. | Required; the same value is passed to the provider |
| `FixedTarget` | Exact canonical subscription and binding-version pairs bound at submission. | Optional |

Matching uses ordinal values. An optional topic does not add a membership requirement. Broadcast requires explicit audience policy approval, and a custom target requires an installed interpretation. Callers construct inline `PushContent` values directly with their contract name, media type, and bytes; a keyed `IPushContentResolver` materializes a reference per bound target. References cannot resolve to further references.

1. **Select and expand.** Control submissions enter public Dispatch once; commands and job bodies continue through `IRequestExecutor`. Execution intersects the submission’s provider permissions with installed providers, then expands logical audiences against current subscriptions in the authorized repository scope. Fixed references keep their first-seen order; repeated pairs collapse and conflicting versions reject the submission. `Unmatched` means no candidate was selected. If a worker lacks the transport for an already bound fixed target or retry, that binding has its own no-send rejection. Conflicting registrations for a selected transport fail the execution before any sends. Push activates only the transports that reach the send stage; activation failure records a no-send rejection for the affected binding.
2. **Check before sending.** Push freezes deadlines using the submission clock and takes the earliest deadline from notification TTL, content constraints, and provider lifetime. Execution rechecks the exact binding, original audience and administrative pause before resolving content or activating the transport. A paused binding is skipped without an attempt. First-party transports recheck eligibility and deadline at their final admission point. A zero TTL is expired.
3. **Record each target.** `PushNotSent` is a result with no attempt number or start time. Unexpected errors after starting the transport yield an attempted `Unknown` unless the provider knows nothing was sent. After the outcome and any retry disposition are known, ordered observers receive that outcome. An observer failure cannot change it or prevent later observers from receiving it.
4. **Preserve results on cancellation.** The original caller token still cancels execution. If previous targets have recorded outcomes, `PushExecutionCanceledException.PartialReport` carries them for in-process callers. The operation can be canceled without exposing a partial report on the public wire. After a retry submission begins, cancellation or a lost reply leaves `retry_unknown` unless an operation was obtained. The recorded delivery verdict is retained in either case.
5. **Retry one endpoint only.** A queued or scheduled send can create a new single-attempt execution after an attempted, confirmed `TransientFailure`. Push takes the later of the policy time and the transport's `RetryAt` lower bound, and checks the budget, deadline, and current eligibility. An unbounded lower bound prevents retry. The retry keeps the original binding version, audience, and content or reference. It rechecks membership without expanding the audience, and rebuilds any signatures at send time. Accepted, unknown, and unattempted outcomes are never retried automatically, including transient preflight results. Immediate sends, including missing-scheduler fallbacks, never retry automatically.

### Enable automatic retries

Call `UseDeliveryBackoff(new PushBackoff(maxAttempts, initial, maximum))` on the `UsePush()` builder to opt all installed transports into the shared policy. The budget includes the initial send. The policy doubles the delay up to the configured maximum before applying jitter, and never shortens a transport's required wait.

Register an unkeyed `IPushRetryPolicy` to supply a different common policy, or a keyed `IPushRetryPolicy` to override it for a specific provider. A keyed policy that declines a retry does not defer to the common policy. Without either registration, Push records the result and schedules no retry. A retry's `Operation` acknowledges scheduling only; the original delivery verdict remains unchanged. A missing scheduler or a failure before invoking it has a separate retry reason from `retry_unknown` after invocation.

## Outbound HTTP transport policy

Push HTTP providers share the named `HttpClient` (`PushConstants.HttpClientName`), `PushHttpHandler`, and `PushDestinationPolicy`:

- **HTTPS by default:** Destinations must be absolute `https://` URIs without embedded userinfo, query-parameter credentials (except explicit POST-only query-parameter exceptions where allowed), or automatic redirects (`AllowAutoRedirect = false`, `UseCookies = false`, `UseProxy = false`).
- **SSRF protection:** DNS resolution pins the outbound socket directly to an approved public IP address. Loopback, RFC 1918 private, link-local, CGNAT, multicast, IPv6 ULA/link-local, IPv4-mapped IPv6 private ranges, and mixed public/private DNS responses are denied by default (`PushDestinationDeniedException`). Internal destinations require an explicit `PushDestinationPolicy` host, port, and IP/CIDR allowlist entry.
- **Final admission:** The shared HTTP client rechecks destination policy after taking a concurrency slot and buffering the body. The provider can await a final eligibility or preparation step before transmission. The client checks `PushHttpDeadline` across the wait and after preparation. A confirmed no-send result omits both `Attempt` and `StartedAt`. Already transmitted work cannot be recalled.
- **Bounded resources:** `PushHttpOptions` bounds request and response body sizes, per-attempt timeouts, and maximum concurrent outbound sends. After response headers arrive, `PushResponseBodyException` retains the status and header values if the body is oversized or interrupted. Providers can classify header-only responses using that evidence; decisions that need the body must treat it as unavailable. Caller cancellation still propagates with the caller's token and carries any observed evidence in its inner exception.

A host can register a keyed `IPushHttpSigner` for a provider's business POSTs. The shared client supplies the authorized request URI, the buffered wire bytes, and the signing time after it acquires capacity. A registered signer must supply headers; failure to sign or a conflicting header prevents the send. These headers cannot replace the target, the final body, authorization, or protocol signatures. Default sends add no application signature. Applications may also submit already-signed business content.

## Web Push delivery

`AddWebPush()` registers the enrollment validator, `WebPushLifetime`, and `WebPushTransport` under `webpush`. Configure `WebPushOptions.VapidPublicKey` and `VapidPrivateKey` with matching base64url-encoded P-256 signing keys. Keep the private key outside source control. `Subject` is optional contact information (`mailto:` or `https:` URI); `TokenLifetime` defaults to 12 hours and must be positive and no longer than 24 hours.

Register the browser-issued HTTPS address and `p256dh` and `auth` values as [protected binding material](subscriptions.md); the host can supply encryption keys through `IWebPushCredentials` instead. VAPID keys authenticate the sender and are separate from subscriber credentials. The transport accepts bytes, text and JSON and rechecks the exact binding before the POST. If protected material rotates while external keys are being retrieved, the transport refreshes the keys once and rechecks the binding again. A replaced binding returns `Revoked`; an invalid protected address or another rotation during the refresh returns `Rejected` without a POST. Revoking host destination permission blocks future requests even if the binding remains active.

At final admission, the transport reads current external browser credentials even when the stored binding is unchanged. It confirms the binding after the lookup and encrypts with the new keys if they rotated while capacity was unavailable. It also refreshes VAPID timing and TTL. A positive remainder below one second produces `TTL: 0`; an elapsed deadline produces no POST. Success means push-service acceptance. `404` and `410` indicate expiration, `429` and `503` are known transient replies and can supply `Retry-After`, and other server errors including `502` and `504` yield `Unknown`. A sanitized relative `Location` identifies the message resource, not a device receipt.

These requirements apply to the provider's outbound HTTP requests. For the inbound Push control HTTP and gRPC APIs, the Web Push protocol requirements are **Not applicable**: neither API is a browser-facing push service.

| Outbound requirement | Provider behavior |
| --- | --- |
| [RFC 8030 §5 and §8](https://www.rfc-editor.org/rfc/rfc8030.html#section-5): POST to the push resource over TLS | **Enforced:** endpoints must satisfy `PushDestinationPolicy` (absolute HTTPS URLs, no redirects, private/loopback IP ranges blocked by default unless explicitly allowlisted). |
| [RFC 8030 §5.2](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.2): include a nonnegative integer `TTL` | **Enforced:** defaults to 28 days, freezes deadlines at submission time, rejects negative or already-expired durations, and truncates nonnegative fractional seconds to whole seconds. |
| [RFC 8030 §§5.3–5.4](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.3): optional urgency and replacement headers | **Enforced** when emitted. `Low`, `Normal`, `High`, and `Urgent` map to `low`, `normal`, `high`, and `high`. `CollapseKey` supplies `Topic` when nonempty; it must use the URL-safe base64 alphabet and be at most 32 characters. This header does not address a `TopicTarget`. |
| [RFC 8291 §§3–4](https://www.rfc-editor.org/rfc/rfc8291.html#section-3) and [RFC 8188 §2](https://www.rfc-editor.org/rfc/rfc8188.html#section-2): encrypt the payload as one `aes128gcm` record | **Enforced:** fresh P-256 key exchange and salt per endpoint; a 16-byte subscription auth secret; one final record. The provider caps plaintext at 3,993 bytes to fit a 4,096-byte encrypted body. |
| [RFC 8292 §§2–3](https://www.rfc-editor.org/rfc/rfc8292.html#section-2): sign VAPID authentication independently of encryption | **Enforced:** sends ES256 `vapid t=..., k=...` credentials using a per-attempt signing key independent of the ephemeral encryption key and bounds the token lifetime to 24 hours. |
| RFC 8292 §2: use the Unicode serialization of the endpoint origin as the token audience | **Partial:** uses the URI authority, with no explicit [RFC 6454 §6.1](https://www.rfc-editor.org/rfc/rfc6454.html#section-6.1) conversion of internationalized domain labels. |
| RFC 8292 §2.1: use a contact URI when providing `sub` | **Application responsibility:** a nonblank `Subject` is sent without validating its scheme. |
| [RFC 8291 §2.1](https://www.rfc-editor.org/rfc/rfc8291.html#section-2.1) and [RFC 8292 §4](https://www.rfc-editor.org/rfc/rfc8292.html#section-4): exchange browser subscription data securely and use the matching key for restricted subscriptions | **Application responsibility:** acquire the subscription with the appropriate public signing key and exchange its data over an authenticated, confidential channel. |
| [RFC 8030 §5.1](https://www.rfc-editor.org/rfc/rfc8030.html#section-5.1): optional delivery receipts | **Not implemented:** Web Push does not request or collect delivery receipts. The optional `Receipt` value only carries a sanitized relative message-resource location. |

`Expired` and `Revoked` outcomes do not automatically delete a stored subscription. Applications that need automatic pruning can act on `PushReport` outcomes or register an outcome observer.

## Standard Webhooks delivery

`AddStandardWebhooks()` selects the signed outbound HTTP provider. It signs the original business bytes by default, or projects business event metadata and JSON data into the recommended envelope when enabled. See [Standard Webhooks](standard-webhooks.md) for signing, endpoint verification, and response handling.

## Extension points

- Register a scoped `IRequestPipelineAdvisor<SendPushRequest, PushResult>` through `TryAddEnumerable` to inspect or gate any immediate, queued, or scheduled submission. The [Push notifications recipe](../../cookbook/push-notifications.md) shows placement and registration.
- Register `AddDeliveryAdvisor<T>()` to filter individual deliveries in the execution scope. `Continue` advances the chain, `Block` records a `policy_denied` rejection, and `Handle` records a skipped send.
- Register `AddDeliveryObserver<T>()` to receive outcomes, including rejected, expired, and skipped targets that never reached the transport. Both chains run by ascending `Order` and deduplicate repeated registration of the same implementation. Push resolves observers once per delivery execution before it sends; if the container cannot activate the observer collection, delivery proceeds without observers. An individual observer whose ordering or callback fails does not prevent other observers from receiving outcomes.
- [Enable automatic retries](#enable-automatic-retries) through the Push builder or a custom `IPushRetryPolicy`.
- Register `AddCustomTargets<TResolver>(provider, kind)` for an application-defined audience. The resolver supplies versioned endpoints and rechecks them; built-in audiences use managed subscriptions.
- Register a keyed `IPushContentResolver` to dereference deferred content contracts at execution time.

## Caveats

Keep addresses and credentials in protected registration material. Metadata is for bounded, non-sensitive provider descriptions. A custom transport supplies only safe classifications and receipts: control-plane responses expose `TransportResult.Reason` and `TransportResult.Receipt`.

## See also

- [Push overview](overview.md)
- [Control plane](control-plane.md)
- [Subscriptions](subscriptions.md)
- [Scheduling persistence](../scheduling/persistence.md)
