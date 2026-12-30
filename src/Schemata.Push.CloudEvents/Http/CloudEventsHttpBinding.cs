using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http;

/// <summary>Sends one CloudEvent over the shared HTTPS client.</summary>
public sealed class CloudEventsHttpBinding(
    IHttpClientFactory http, HttpCloudEventRequest requestFactory, TimeProvider clock
) : ICloudEventBinding
{
    /// <inheritdoc />
    public CloudEventsDestination CreateDestination(PushBindingMaterial material, IReadOnlyDictionary<string, string?> metadata,
                                                    IReadOnlySet<string> allowedExtensions) {
        if (!Uri.TryCreate(material.Address, UriKind.Absolute, out var address) || !CloudEventsHttpDestination.IsValidAddress(address)) {
            throw new CloudEventFormatException("cloudevents.invalid_destination");
        }
        return new CloudEventsHttpDestination(address, CloudEventsHttpDestination.ReadMode(metadata), allowedExtensions);
    }

    /// <inheritdoc />
    public async ValueTask<TransportResult> SendAsync(
        CloudEventsDestination destination, CloudEvent value, PushAttempt attempt, CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        if (destination is not CloudEventsHttpDestination target || target.Binding != CloudEventsConstants.Bindings.Http) {
            return new PushNotSent(TransportStatus.Rejected, CloudEventsConstants.DestinationTypeMismatch);
        }

        HttpRequestMessage request;
        try {
            if (!CloudEventsHttpDestination.IsValidAddress(target.Address)) {
                return new PushNotSent(TransportStatus.Rejected, "cloudevents.invalid_destination");
            }
            if (attempt.Delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
                return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
            }
            request = requestFactory.Create(target, value);
        } catch (CloudEventFormatException ex) {
            return new PushNotSent(TransportStatus.Rejected, ex.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, "http.preparation_failed");
        }

        using (request) {
            ct.ThrowIfCancellationRequested();
            if (attempt.Delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
                return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
            }

            if (target.BeforeSend is { } admit) request.Options.Set(PushHttpHandler.BeforeSend, async (_, _, token) => (await admit(token)).Denial);
            if (target.HttpSigner is { } signer) request.Options.Set(PushHttpHandler.Signer, (signer, clock));
            if (attempt.Delivery.ExpiresAt is { } expiresAt) {
                request.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, clock));
            }
            using var client = http.CreateClient(PushConstants.HttpClientName);
            HttpResponseMessage response;
            try {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (PushHttpAdmissionException error) {
                return error.Result;
            } catch (PushResponseBodyException evidence) {
                response = evidence.CreateHeaderResponse();
            } catch (PushDestinationDeniedException error) {
                ct.ThrowIfCancellationRequested();
                return error.Reason == PushConstants.TtlElapsed
                    ? new PushNotSent(TransportStatus.Expired, PushConstants.TtlElapsed)
                    : new PushNotSent(TransportStatus.Rejected, "destination-denied");
            } catch (Exception) {
                ct.ThrowIfCancellationRequested();
                return new TransportResult(TransportStatus.Unknown, "http.transport_error");
            }
            using (response) {
                return HttpCloudEventResponse.Classify(response, clock.GetUtcNow());
            }
        }
    }
}
