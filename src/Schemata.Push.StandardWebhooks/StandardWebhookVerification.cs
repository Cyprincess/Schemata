using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Application observer for an actual transition from verified to paused.</summary>
public interface IStandardWebhookPauseObserver
{
    /// <summary>Observes a committed pause of the exact subscription version.</summary>
    ValueTask PausedAsync(PushEndpoint endpoint, string reason, CancellationToken ct = default);
}

/// <summary>Performs WEV challenge exchange for an authorized managed subscription.</summary>
public sealed class StandardWebhookVerification(IHttpClientFactory http, StandardWebhookRequest request,
    StandardWebhookSigning signing, TimeProvider clock, IServiceProvider services)
{
    /// <summary>Verifies an exact subscription in the current authorized repository scope.</summary>
    public async ValueTask<PushVerificationResult> VerifyAsync(PushEndpoint endpoint, CancellationToken ct = default) {
        if (endpoint.Provider != StandardWebhookConstants.Provider) return new(PushVerificationStatus.Rejected, "invalid-endpoint");
        var check = await services.GetRequiredService<PushVerification>().RunAsync(endpoint, null, ct);
        return check.Result;
    }

    internal async ValueTask<PushVerificationEvidence> ProbeAsync(PushEndpoint endpoint, SchemataPushSubscription binding,
        Func<CancellationToken, ValueTask<bool>> isCurrent, CancellationToken ct) {
        var material = services.GetRequiredService<PushBindingProtection>().ReadBinding(binding);
        if (material is null || !Uri.TryCreate(material.Address, UriKind.Absolute, out var address)) return Reject("invalid-address");
        if (binding.ProviderKey is not { } endpointId || !StandardWebhookRequest.IsValidProtocolId(endpointId)) return Reject("invalid-endpoint-id");
        var source = services.GetService<IStandardWebhookKeys>();
        var challenge = StandardWebhookChallenge.Create();
        var messageId = StandardWebhookConstants.Prefixes.VerificationId + Guid.NewGuid().ToString("N");
        using var owned = source is null ? ManagedWebhookKeys.Read(material, binding.Timestamp) : null;
        StandardWebhookKeySet? keys;
        try {
            keys = source is null ? owned?.KeySet : await source.GetAsync(endpoint, ct);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return Reject("key-lookup-failed");
        }
        if (keys is null) return Reject("missing-signing-keys");
        var signingAt = clock.GetUtcNow();
        HttpRequestMessage post;
        try {
            post = await request.CreateAsync(address, endpointId, messageId, signingAt, PushConstants.MediaTypes.OctetStream,
                ReadOnlyMemory<byte>.Empty, keys, challenge, ct);
        } catch (StandardWebhookProtocolException error) {
            ct.ThrowIfCancellationRequested();
            return Reject(error.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return Defer("verification-preparation-failed");
        }

        var sentKeys = keys;
        using (post) {
            post.Options.Set(PushHttpHandler.BeforeSend, async (_, _, token) => {
                var currentKeys = source is null ? keys : await source.GetAsync(endpoint, token);
                if (currentKeys is null) return new PushNotSent(TransportStatus.Rejected, "missing-signing-keys");
                var now = clock.GetUtcNow();
                if (currentKeys.Revision != keys.Revision || now.ToUnixTimeSeconds() != signingAt.ToUnixTimeSeconds()) {
                    var refresh = request.RefreshSignatureAsync(post, endpointId, messageId, now, ReadOnlyMemory<byte>.Empty, currentKeys, token, challenge);
                    var waited = !refresh.IsCompletedSuccessfully;
                    await refresh;
                    if (waited && source is not null && (await source.GetAsync(endpoint, token))?.Revision != currentKeys.Revision) {
                        return new PushNotSent(TransportStatus.Revoked, "verification-stale");
                    }
                }
                sentKeys = currentKeys;
                return await isCurrent(token) ? null : new PushNotSent(TransportStatus.Revoked, "verification-stale");
            });

            using var client = http.CreateClient(PushConstants.HttpClientName);
            HttpResponseMessage response;
            try {
                response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct);
            } catch (OperationCanceledException error) when (ct.IsCancellationRequested) {
                if (PushHttpHandler.FindResponseBody(error) is not { } evidence || (int)evidence.StatusCode is >= 200 and <= 299) throw;
                response = evidence.CreateHeaderResponse();
            } catch (PushResponseBodyException evidence) {
                response = evidence.CreateHeaderResponse();
            } catch (PushHttpAdmissionException denied) {
                return denied.Result.Status == TransportStatus.Revoked
                    ? new(PushVerificationEvidenceKind.Stale) : Reject(denied.Result.Reason ?? "verification-denied");
            } catch (PushDestinationDeniedException error) when (error.Reason == PushHttpHandler.CapacityUnavailable) {
                return Defer(PushHttpHandler.CapacityUnavailable);
            } catch (PushDestinationDeniedException) {
                return Reject("destination-denied");
            } catch (Exception) {
                ct.ThrowIfCancellationRequested();
                return post.Options.TryGetValue(PushHttpHandler.TransmissionStarted, out var started) && started
                    ? WithExternalRevisionCheck(new(PushVerificationEvidenceKind.Deny, "verification-timeout"))
                    : Defer("verification-admission-failed");
            }

            using (response) {
                var code = (int)response.StatusCode;
                var retry = StandardWebhookDeliveryPolicy.RetryAt(response, clock.GetUtcNow());
                if (code == 410) return WithExternalRevisionCheck(new(PushVerificationEvidenceKind.Retire, "endpoint-gone", retry));
                if (!response.IsSuccessStatusCode) {
                    return WithExternalRevisionCheck(new(PushVerificationEvidenceKind.Deny,
                        code is >= 300 and < 400 ? "redirect-denied" : "remote-verification-failed", retry));
                }

                ct.ThrowIfCancellationRequested();
                IReadOnlyList<string> expected;
                try {
                    expected = await ComputeExpectedResponsesAsync(signing.Select(sentKeys), endpointId, challenge, ct);
                } catch (StandardWebhookProtocolException error) {
                    ct.ThrowIfCancellationRequested();
                    return Reject(error.Reason);
                } catch (Exception) {
                    ct.ThrowIfCancellationRequested();
                    return Defer("challenge-derivation-failed", retry);
                }

                return WithExternalRevisionCheck(StandardWebhookChallenge.Matches(response, expected)
                    ? new(PushVerificationEvidenceKind.Grant, RetryAt: retry, VerifiedKeyRevision: source is null ? null : sentKeys.Revision)
                    : new(PushVerificationEvidenceKind.Deny, "challenge-mismatch", retry));
            }
        }

        PushVerificationEvidence WithExternalRevisionCheck(PushVerificationEvidence evidence) {
            if (source is null) return evidence;

            var revision = sentKeys.Revision;
            var retryAt = evidence.RetryAt;
            return evidence with { Recheck = RecheckAsync };

            async ValueTask<PushVerificationEvidence?> RecheckAsync(CancellationToken token) {
                try {
                    token.ThrowIfCancellationRequested();
                    var current = await source.GetAsync(endpoint, token);
                    token.ThrowIfCancellationRequested();
                    return current?.Revision == revision ? null : new(PushVerificationEvidenceKind.Stale);
                } catch (Exception) {
                    return Defer("key-lookup-failed", retryAt);
                }
            }
        }
    }

    internal async ValueTask OnPausedAsync(PushEndpoint endpoint, string reason, CancellationToken ct) {
        foreach (var observer in services.GetServices<IStandardWebhookPauseObserver>()) {
            try {
                await observer.PausedAsync(endpoint, reason, ct);
            } catch (Exception) {
                services.GetService<ILogger<StandardWebhookVerification>>()?.LogWarning(StandardWebhookConstants.Events.PauseObserverFailed,
                    "Standard Webhooks pause observer failed for endpoint {Reference}.", endpoint.Reference);
            }
        }
    }

    private static PushVerificationEvidence Reject(string reason) => new(PushVerificationEvidenceKind.Reject, reason);

    private static PushVerificationEvidence Defer(string reason, DateTimeOffset? retryAt = null) =>
        new(PushVerificationEvidenceKind.Defer, reason, retryAt);

    private static async ValueTask<IReadOnlyList<string>> ComputeExpectedResponsesAsync(
        IReadOnlyList<StandardWebhookSigning.SelectedKey> keys, string endpointId, string challenge, CancellationToken ct
    ) {
        var expected = new List<string>(keys.Count);
        foreach (var (key, _) in keys) {
            if (key is IStandardWebhookV1VerificationKey v1) {
                var mac = await v1.ChallengeMacAsync(challenge, ct);
                if (mac.Length != StandardWebhookConstants.V1SignatureBytes) throw new StandardWebhookProtocolException("invalid-challenge-mac");
                expected.Add(StandardWebhookConstants.Schemes.V1 + "," + Convert.ToBase64String(mac.Span));
            } else if (key is IStandardWebhookV2aKey v2a) {
                expected.Add(StandardWebhookChallenge.ForPublicKey(v2a.PublicKey.Span, endpointId, challenge));
            } else {
                throw new StandardWebhookProtocolException(StandardWebhookConstants.VerificationKeyUnsupported);
            }
        }
        return expected;
    }
}
