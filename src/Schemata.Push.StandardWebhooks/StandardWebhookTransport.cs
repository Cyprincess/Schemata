using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Signs and sends the single Standard Webhooks binding selected by Push.</summary>
public sealed class StandardWebhookTransport(
    IHttpClientFactory http, StandardWebhookRequest request, TimeProvider clock, IServiceProvider services
) : IPushTransport
{
    private static readonly TimeSpan SettlementTimeout = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public async ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var delivery = attempt.Delivery;
        var endpoint = delivery.Endpoint;
        if (!string.Equals(endpoint.Provider, StandardWebhookConstants.Provider, StringComparison.Ordinal)) {
            return new PushNotSent(TransportStatus.Rejected, "provider-mismatch");
        }
        if (!StandardWebhookRequest.IsValidProtocolId(delivery.NotificationId)) {
            return new PushNotSent(TransportStatus.Rejected, "invalid-message-id");
        }
        if (delivery.NotificationId.StartsWith(StandardWebhookConstants.Prefixes.VerificationId, StringComparison.Ordinal)) {
            return new PushNotSent(TransportStatus.Rejected, "reserved-message-id");
        }
        if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
            return new PushNotSent(TransportStatus.Expired, StandardWebhookConstants.TtlElapsed);
        }

        var subscriptions = services.GetService<ISubscriptionTargets>();
        if (subscriptions is null) return new PushNotSent(TransportStatus.Rejected, PushConstants.TargetCheckFailed);
        var protection = new PushBindingProtection(services.GetRequiredService<IDataProtectionProvider>());
        var state = services.GetRequiredService<PushBindingStateStore>();
        var verification = PushVerification.IsEnabled(services, endpoint.Provider);
        SchemataPushSubscription row;
        HttpRequestMessage post;
        ReadOnlyMemory<byte> body;
        DateTimeOffset signingAt;
        string endpointId;
        IStandardWebhookKeys? keySource;
        IPushHttpSigner? signer;
        try {
            var selected = await subscriptions.FindAsync(endpoint, delivery.Audience, ct);
            if (selected is null) return new PushNotSent(TransportStatus.Revoked, StandardWebhookConstants.EndpointVersionMismatch);
            row = selected;
            if (row.Paused) return new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused);
            var material = protection.ReadBinding(row);
            if (material is null || !Uri.TryCreate(material.Address, UriKind.Absolute, out var address)) {
                return new PushNotSent(TransportStatus.Rejected, "invalid-address");
            }
            StandardWebhookRequest.ValidateAddress(address);
            if (row.ProviderKey is not { } selectedId) return new PushNotSent(TransportStatus.Rejected, "invalid-endpoint-id");
            var permission = state.Read(row);
            if (CheckPermission(permission, verification) is { } denied) return denied;
            endpointId = selectedId;
            body = delivery.Content.Bytes;
            var mediaType = delivery.Content.MediaType;
            if (services.GetService<StandardWebhookJson>() is { } json) {
                body = json.Encode(delivery);
                mediaType = PushConstants.MediaTypes.Json;
            }

            keySource = services.GetService<IStandardWebhookKeys>();
            signer = services.GetKeyedService<IPushHttpSigner>(endpoint.Provider);
            var owned = keySource is null ? ManagedWebhookKeys.Read(material, row.Timestamp) : null;
            using (owned) {
                var keys = keySource is null ? owned?.KeySet : await keySource.GetAsync(endpoint, ct);
                if (keys is null) return new PushNotSent(TransportStatus.Rejected, "missing-signing-keys");
                if (keySource is not null) {
                    var refreshed = await subscriptions.FindAsync(endpoint, delivery.Audience, ct);
                    if (refreshed is null) return new PushNotSent(TransportStatus.Revoked, StandardWebhookConstants.EndpointVersionMismatch);
                    if (refreshed.Paused) return new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused);
                    permission = state.Read(refreshed);
                    if (CheckPermission(permission, verification) is { } withheld) return withheld;
                    row = refreshed;
                }
                if (CheckVerifiedKey(permission, verification, keySource is null ? null : keys.Revision) is { } unverified) return unverified;
                signingAt = clock.GetUtcNow();
                if (delivery.RemainingAt(signingAt) <= TimeSpan.Zero) {
                    return new PushNotSent(TransportStatus.Expired, StandardWebhookConstants.TtlElapsed);
                }
                post = await request.CreateAsync(address, endpointId, delivery.NotificationId, signingAt, mediaType, body, keys, null, ct);
            }
        } catch (StandardWebhookProtocolException error) {
            return new PushNotSent(TransportStatus.Rejected, error.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, "request-preparation-failed");
        }

        async ValueTask<PushNotSent?> Admit(CancellationToken token) {
            try {
                var external = keySource is null ? null : await keySource.GetAsync(endpoint, token);
                var current = await subscriptions.FindAsync(endpoint, delivery.Audience, token);
                if (current is null) return new PushNotSent(TransportStatus.Revoked, StandardWebhookConstants.EndpointVersionMismatch);
                if (current.Paused) return new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused);
                var permission = state.Read(current);
                if (CheckPermission(permission, verification) is { } denied) return denied;
                if (keySource is not null && external is null) return new PushNotSent(TransportStatus.Rejected, "missing-signing-keys");
                if (CheckVerifiedKey(permission, verification, external?.Revision) is { } unverified) return unverified;
                var now = clock.GetUtcNow();
                if (delivery.RemainingAt(now) <= TimeSpan.Zero) {
                    return new PushNotSent(TransportStatus.Expired, StandardWebhookConstants.TtlElapsed);
                }

                if (keySource is not null || !StringComparer.Ordinal.Equals(current.ProtectedBinding, row.ProtectedBinding)
                 || now.ToUnixTimeSeconds() != signingAt.ToUnixTimeSeconds()) {
                    var latest = protection.ReadBinding(current);
                    if (latest is null || !Uri.TryCreate(latest.Address, UriKind.Absolute, out var address)) {
                        return new PushNotSent(TransportStatus.Rejected, "invalid-address");
                    }
                    StandardWebhookRequest.ValidateAddress(address);
                    if (!StringComparer.Ordinal.Equals(post.RequestUri?.OriginalString, latest.Address)) {
                        return new PushNotSent(TransportStatus.Revoked, "endpoint-changed");
                    }

                    using var owned = keySource is null ? ManagedWebhookKeys.Read(latest, current.Timestamp) : null;
                    var keys = keySource is null ? owned?.KeySet : external;
                    if (keys is null) return new PushNotSent(TransportStatus.Rejected, "missing-signing-keys");
                    signingAt = clock.GetUtcNow();
                    var signing = request.RefreshSignatureAsync(post, endpointId, delivery.NotificationId, signingAt, body, keys, token);
                    var waited = !signing.IsCompletedSuccessfully;
                    await signing;
                    if (waited) {
                        if (keySource is not null && (await keySource.GetAsync(endpoint, token))?.Revision != keys.Revision) {
                            return new PushNotSent(TransportStatus.Rejected, "signing-keys-rotated");
                        }
                        var latestRow = await subscriptions.FindAsync(endpoint, delivery.Audience, token);
                        if (latestRow is null) return new PushNotSent(TransportStatus.Revoked, StandardWebhookConstants.EndpointVersionMismatch);
                        if (latestRow.Paused) return new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused);
                        if (latestRow.ProtectedBinding != current.ProtectedBinding) return new PushNotSent(TransportStatus.Rejected, "signing-keys-rotated");
                        permission = state.Read(latestRow);
                        if (CheckPermission(permission, verification) is { } withheld) return withheld;
                        if (CheckVerifiedKey(permission, verification, external?.Revision) is { } stale) return stale;
                        current = latestRow;
                    }
                }

                row = current;
                return delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero
                    ? new PushNotSent(TransportStatus.Expired, StandardWebhookConstants.TtlElapsed) : null;
            } catch (StandardWebhookProtocolException error) {
                token.ThrowIfCancellationRequested();
                return new PushNotSent(TransportStatus.Rejected, error.Reason);
            } catch (Exception) {
                token.ThrowIfCancellationRequested();
                return new PushNotSent(TransportStatus.Rejected, StandardWebhookConstants.EndpointLookupFailed);
            }
        }

        using (post) {
            post.Options.Set(PushHttpHandler.BeforeSend, (_, _, token) => Admit(token));
            if (signer is not null) {
                post.Options.Set(PushHttpHandler.Signer, (signer, clock));
            }
            if (delivery.ExpiresAt is { } expiresAt) {
                post.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, clock));
            }
            using var client = http.CreateClient(PushConstants.HttpClientName);
            HttpResponseMessage response;
            try {
                response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct);
            } catch (OperationCanceledException error) when (ct.IsCancellationRequested) {
                if (PushHttpHandler.FindResponseBody(error) is { StatusCode: HttpStatusCode.Gone }) {
                    await RetireAsync(subscriptions, delivery, row.Timestamp);
                }
                throw;
            } catch (PushHttpAdmissionException error) {
                return error.Result;
            } catch (PushResponseBodyException error) {
                response = error.CreateHeaderResponse();
            } catch (PushDestinationDeniedException error) {
                ct.ThrowIfCancellationRequested();
                return error.Reason == PushConstants.TtlElapsed
                    ? new PushNotSent(TransportStatus.Expired, PushConstants.TtlElapsed)
                    : new PushNotSent(TransportStatus.Rejected, "destination-denied");
            } catch (Exception) {
                ct.ThrowIfCancellationRequested();
                return new TransportResult(TransportStatus.Unknown, "transport-failed");
            }

            using (response) {
                var result = StandardWebhookDeliveryPolicy.Classify(response, clock.GetUtcNow());
                if (response.StatusCode == HttpStatusCode.Gone && await RetireAsync(subscriptions, delivery, row.Timestamp) is { } failure) {
                    return new TransportResult(TransportStatus.Revoked, failure);
                }
                return result;
            }
        }
    }

    private PushNotSent? CheckPermission(PushBindingState state, bool verification) => state.Permission switch {
        PushBindingPermission.Paused => new(TransportStatus.Skipped, "endpoint-verification-paused"),
        PushBindingPermission.Pending when verification => new(TransportStatus.Skipped, "endpoint-verification-pending"),
        _ => PushBindingStateStore.CheckPause(state, clock.GetUtcNow(), "endpoint-rate-limited"),
    };

    private static PushNotSent? CheckVerifiedKey(PushBindingState state, bool verification, Guid? keyRevision) =>
        verification && state.VerifiedKeyRevision != keyRevision
            ? new(TransportStatus.Skipped, "endpoint-verification-pending") : null;

    private async ValueTask<string?> RetireAsync(ISubscriptionTargets subscriptions, PushDelivery delivery, Guid timestamp) {
        using var settleCts = new CancellationTokenSource(SettlementTimeout);
        try {
            return await subscriptions.RetireAsync(delivery.Endpoint, timestamp, settleCts.Token)
                ? null : StandardWebhookConstants.EndpointVersionMismatch;
        } catch (Exception) {
            services.GetService<ILogger<StandardWebhookTransport>>()?.LogWarning(StandardWebhookConstants.Events.RetirementFailed,
                "Standard Webhooks endpoint retirement failed for delivery {DeliveryId}.", delivery.Id);
            return "endpoint-retirement-failed";
        }
    }
}
