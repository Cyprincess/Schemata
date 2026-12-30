using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http.WebHooks;

/// <summary>Sends a CloudEvent to an authorized Web Hooks binding.</summary>
public sealed class CloudEventsWebHookBinding(IHttpClientFactory http, HttpCloudEventRequest requestFactory,
    TimeProvider clock, IServiceProvider services, WebHookConsent consent, WebHookResponse responseClassifier) : ICloudEventBinding
{
    /// <inheritdoc />
    public CloudEventsDestination CreateDestination(PushBindingMaterial material, IReadOnlyDictionary<string, string?> metadata,
                                                    IReadOnlySet<string> allowedExtensions) =>
        CloudEventsWebHookDestination.FromBinding(material, metadata, allowedExtensions);

    /// <inheritdoc />
    public async ValueTask<TransportResult> SendAsync(CloudEventsDestination destination, CloudEvent value, PushAttempt attempt,
                                                     CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (destination is not CloudEventsWebHookDestination { BeforeSend: { } readCurrent } target) {
            return new PushNotSent(TransportStatus.Rejected, CloudEventsConstants.DestinationTypeMismatch);
        }
        if (!CloudEventsHttpDestination.IsValidAddress(target.Address) || !WebHookConsent.IsValidDnsOrigin(target.Origin)
         || !Enum.IsDefined(target.Consent) || target.RequestedRate is <= 0 || target.HasQueryToken()) {
            return new PushNotSent(TransportStatus.Rejected, "webhooks.invalid_destination");
        }
        var delivery = attempt.Delivery;
        var endpoint = delivery.Endpoint;
        if (Expired()) return ExpiredResult();

        var states = services.GetRequiredService<PushBindingStateStore>();
        var subscriptions = services.GetRequiredService<ISubscriptionTargets>();
        IWebHookCredentials? credentialSource;
        try {
            credentialSource = services.GetService<IWebHookCredentials>();
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, "webhooks.credentials_lookup_failed");
        }
        var negotiated = false;

        using var client = http.CreateClient(PushConstants.HttpClientName);
        while (true) {
            HttpRequestMessage post;
            try {
                post = requestFactory.Create(target, value);
            } catch (CloudEventFormatException error) {
                return new PushNotSent(TransportStatus.Rejected, error.Reason);
            }
            using (post) {
                if (post.Content is { Headers.ContentType: null }) {
                    return new PushNotSent(TransportStatus.Rejected, "webhooks.content_type_required");
                }
                post.Headers.TryAddWithoutValidation(WebHookConsent.OriginHeader, target.Origin);
                string? admittedMaterial = null;
                Guid admittedRevision = default;
                int? permittedRate = null;
                PushBindingState? reservation = null;
                var needsConsent = false;

                post.Options.Set(PushHttpHandler.BeforeSend, async (body, validateEgress, token) => {
                    try {
                        WebHookToken? signedToken = null;
                        for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                            WebHookToken? credential = null;
                            if (credentialSource is not null) {
                                try {
                                    credential = await credentialSource.GetAsync(endpoint, token);
                                } catch (Exception) {
                                    token.ThrowIfCancellationRequested();
                                    return new(TransportStatus.Rejected, "webhooks.credentials_lookup_failed");
                                }
                            }

                            var (row, denied) = await readCurrent(token);
                            if (denied is not null) return denied;
                            if (row is not { ProtectedBinding: { } material }) return Revoked();
                            if (Expired()) return ExpiredResult();
                            var current = consent.ReadTarget(row);
                            if (current is null || current.Origin != target.Origin || current.Address.OriginalString != target.Address.OriginalString) return Revoked();

                            var selectedToken = credentialSource is null ? current.Token : credential;
                            if (selectedToken is null) return new(TransportStatus.Rejected, "webhooks.credentials_missing");
                            var state = states.Read(row);
                            var now = clock.GetUtcNow();
                            if (PushBindingStateStore.CheckPause(state, now, "webhooks.rate_limited") is { } pause) return pause;
                            if (current.Consent != WebHookConsentMode.ApplicationApproved && state.Permission != PushBindingPermission.Granted) {
                                needsConsent = !negotiated && current.Consent == WebHookConsentMode.VerifyOnFirstSend;
                                return new(TransportStatus.Rejected, "webhooks.consent_required");
                            }

                            if (signedToken is null) {
                                post.RequestUri = target.Address;
                                post.Headers.Remove("Authorization");
                                post.Headers.CacheControl = null;
                                if (!TryApplyToken(post, target.Address, selectedToken)) return new(TransportStatus.Rejected, "webhooks.invalid_credentials");
                                validateEgress();
                                if (target.HttpSigner is { } signer) {
                                    var signing = PushHttpHandler.ApplySignatureAsync(post, signer, body, clock, token);
                                    var waited = !signing.IsCompletedSuccessfully;
                                    await signing;
                                    signedToken = selectedToken;
                                    if (waited) continue;
                                }
                            } else if (signedToken != selectedToken) {
                                return new(TransportStatus.Rejected, "cloudevents.binding_rotated");
                            }

                            token.ThrowIfCancellationRequested();
                            now = clock.GetUtcNow();
                            if (delivery.RemainingAt(now) <= TimeSpan.Zero) return ExpiredResult();
                            validateEgress();
                            permittedRate = current.Consent == WebHookConsentMode.ApplicationApproved ? current.RequestedRate : state.AllowedRate;
                            if (permittedRate is { } limit) {
                                var reserved = PushBindingStateStore.Reserve(state, limit, now, out var availableAt);
                                if (reserved is null) return new(TransportStatus.TransientFailure, "webhooks.rate_limited", retryAt: availableAt);
                                if (!await states.WriteAsync(row, reserved, token)) continue;
                                reservation = reserved;
                            }
                            admittedMaterial = material;
                            admittedRevision = state.Revision;
                            return null;
                        }
                        return new(TransportStatus.Rejected, "webhooks.admission_failed");
                    } catch (Exception error) when (error is not (PushDestinationDeniedException or PushHttpAdmissionException)) {
                        token.ThrowIfCancellationRequested();
                        return new(TransportStatus.Rejected, "webhooks.admission_failed");
                    }
                });

                if (delivery.ExpiresAt is { } expiresAt) {
                    post.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, clock));
                }

                HttpResponseMessage response;
                PushResponseBodyFailure? bodyFailure = null;
                try {
                    response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct);
                } catch (PushHttpAdmissionException error) when (needsConsent) {
                    negotiated = true;
                    try {
                        if (await consent.VerifyAsync(endpoint, target, delivery, ct) != WebHookConsentOutcome.Granted) {
                            return Expired() ? ExpiredResult() : error.Result;
                        }
                    } catch (PushHttpAdmissionException denial) {
                        return denial.Result;
                    } catch (PushDestinationDeniedException denial) {
                        return ClassifyDenial(denial);
                    }
                    continue;
                } catch (PushHttpAdmissionException error) {
                    return error.Result;
                } catch (OperationCanceledException error) when (ct.IsCancellationRequested) {
                    if (admittedMaterial is { } observed && PushHttpHandler.FindResponseBody(error) is {
                         StatusCode: HttpStatusCode.Gone or HttpStatusCode.TooManyRequests,
                    } evidence) {
                        using var headers = evidence.CreateHeaderResponse();
                        await responseClassifier.ClassifyAsync(headers, endpoint, observed, admittedRevision, clock.GetUtcNow(),
                            permittedRate, evidence.Failure);
                    } else if (!post.Options.TryGetValue(PushHttpHandler.TransmissionStarted, out var started) || !started) {
                        await ReleaseUnsentAsync();
                    }
                    throw;
                } catch (PushResponseBodyException evidence) {
                    response = evidence.CreateHeaderResponse();
                    bodyFailure = evidence.Failure;
                } catch (PushDestinationDeniedException denial) {
                    await ReleaseUnsentAsync();
                    return ClassifyDenial(denial);
                } catch (Exception) {
                    ct.ThrowIfCancellationRequested();
                    return new TransportResult(TransportStatus.Unknown, "webhooks.transport_error");
                }

                using (response) {
                    return await responseClassifier.ClassifyAsync(response, endpoint, admittedMaterial, admittedRevision, clock.GetUtcNow(),
                        permittedRate, bodyFailure);
                }

                async ValueTask ReleaseUnsentAsync() {
                    if (reservation is not { } reserved) return;
                    using var settlement = new CancellationTokenSource(PushBindingStateStore.SettlementTimeout);
                    try {
                        for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                            var row = await subscriptions.FindAsync(endpoint, settlement.Token);
                            if (row is null || !StringComparer.Ordinal.Equals(row.ProtectedBinding, admittedMaterial)) return;
                            var current = states.Read(row);
                            if (current.Revision != reserved.Revision || current.WindowStart != reserved.WindowStart || current.Used == 0) return;
                            if (await states.WriteAsync(row, current with { Used = current.Used - 1 }, settlement.Token)) return;
                        }
                    } catch (Exception failure) {
                        services.GetService<ILogger<CloudEventsWebHookBinding>>()?.LogWarning(
                            "Web Hooks allowance for {Reference} could not be restored ({ErrorType}).", endpoint.Reference, failure.GetType().Name);
                    }
                }
            }
        }

        bool Expired() => delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero;
    }

    private static PushNotSent Revoked() => new(TransportStatus.Revoked, CloudEventsConstants.EndpointUnavailable);
    private static PushNotSent ExpiredResult() => new(TransportStatus.Expired, CloudEventsConstants.Expired);

    private static PushNotSent ClassifyDenial(PushDestinationDeniedException denial) => denial.Reason switch {
        PushConstants.TtlElapsed => ExpiredResult(),
        PushHttpHandler.CapacityUnavailable => new(TransportStatus.TransientFailure, PushHttpHandler.CapacityUnavailable),
        _ => new(TransportStatus.Rejected, "destination-denied"),
    };

    private static bool TryApplyToken(HttpRequestMessage request, Uri address, WebHookToken token) {
        switch (token) {
            case WebHookToken.Header header:
                if (string.IsNullOrWhiteSpace(header.Scheme) || string.IsNullOrWhiteSpace(header.Value)
                 || ContainsHeaderControl(header.Scheme, allowWhitespace: false) || ContainsHeaderControl(header.Value, allowWhitespace: true)) {
                    return false;
                }
                return request.Headers.TryAddWithoutValidation("Authorization", $"{header.Scheme} {header.Value}");

            case WebHookToken.Query query:
                if (string.IsNullOrWhiteSpace(query.Value) || ContainsHeaderControl(query.Value, allowWhitespace: true)) {
                    return false;
                }
                var original = address.OriginalString;
                var queryIndex = original.IndexOf('?');
                var separator = queryIndex < 0 ? "?"
                    : queryIndex == original.Length - 1 || original.EndsWith('&') ? string.Empty : "&";
                if (!Uri.TryCreate(original + separator + CloudEventsWebHookDestination.AccessTokenKey + "=" + Uri.EscapeDataString(query.Value),
                        UriKind.Absolute, out var uri)
                 || !CloudEventsHttpDestination.IsValidAddress(uri)) {
                    return false;
                }
                request.RequestUri = uri;
                request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                return true;

            default:
                return false;
        }
    }

    private static bool ContainsHeaderControl(string value, bool allowWhitespace) {
        foreach (var c in value) {
            if (char.IsControl(c) || (!allowWhitespace && char.IsWhiteSpace(c))) return true;
        }
        return false;
    }
}
