using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Nats;

/// <summary>Signals definitive rejection before a publication is transmitted.</summary>
public sealed class NatsPreSendException(string reason) : Exception(reason)
{
    /// <summary>Safe, non-sensitive pre-send denial code.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Publishes one structured JSON CloudEvent to Core NATS.</summary>
public sealed class NatsCloudEventBinding(
    NatsPublisher publisher, JsonCloudEventFormat json, TimeProvider clock
) : ICloudEventBinding
{
    /// <inheritdoc />
    public CloudEventsDestination CreateDestination(PushBindingMaterial material, IReadOnlyDictionary<string, string?> metadata,
                                                    IReadOnlySet<string> allowedExtensions) {
        if (!metadata.TryGetValue(CloudEventsConstants.RegistrationConnection, out var connection) || string.IsNullOrWhiteSpace(connection)) {
            throw new CloudEventFormatException("nats.connection_not_configured");
        }
        return new NatsCloudEventDestination(connection, material.Address, allowedExtensions);
    }

    /// <inheritdoc />
    public async ValueTask<TransportResult> SendAsync(
        CloudEventsDestination destination, CloudEvent value, PushAttempt attempt, CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        if (destination is not NatsCloudEventDestination target) {
            return new PushNotSent(TransportStatus.Rejected, CloudEventsConstants.DestinationTypeMismatch);
        }
        if (string.IsNullOrWhiteSpace(target.Connection)) {
            return new PushNotSent(TransportStatus.Rejected, "nats.connection_not_configured");
        }
        if (!IsValidPublishSubject(target.Subject)) {
            return new PushNotSent(TransportStatus.Rejected, "cloudevents.invalid_nats_subject");
        }

        var delivery = attempt.Delivery;
        ReadOnlyMemory<byte> utf8;
        try {
            if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
                return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
            }
            utf8 = json.Encode(value);
        } catch (CloudEventFormatException ex) {
            return new PushNotSent(TransportStatus.Rejected, ex.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, "nats.preparation_failed");
        }

        var admit = target.BeforeSend;
        try {
            var denied = await publisher.PublishAsync(target.Connection, target.Subject, utf8, delivery,
                admit is null ? null : async token => (await admit(token)).Denial, ct);
            return denied ?? new TransportResult(TransportStatus.Unknown, "nats.unconfirmed");
        } catch (NatsPreSendException ex) {
            ct.ThrowIfCancellationRequested();
            var status = ex.Reason == CloudEventsConstants.Expired ? TransportStatus.Expired : TransportStatus.Rejected;
            return new PushNotSent(status, ex.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new TransportResult(TransportStatus.Unknown, "nats.transport_error");
        }
    }

    internal static bool IsValidPublishSubject(string? subject) {
        if (string.IsNullOrEmpty(subject) || subject[0] == '.' || subject[^1] == '.') {
            return false;
        }
        var previous = '\0';
        foreach (var c in subject) {
            if (c <= 0x20 || c >= 0x7F || c is '*' or '>' || (c == '.' && previous == '.')) {
                return false;
            }
            previous = c;
        }
        return true;
    }
}
