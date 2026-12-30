using System;
using System.Threading;
using System.Threading.Tasks;
using NATS.Client.Core;
using Schemata.Push.Skeleton;

namespace Schemata.Push.CloudEvents.Nats;

/// <summary>Application-owned NATS connection lookup keyed by approved connection alias.</summary>
public interface INatsConnectionProvider
{
    /// <summary>Returns the configured connection, or <see langword="null" /> for an unavailable alias.</summary>
    INatsConnection? GetConnection(string connection);
}

/// <summary>Issues one Core publish through the application-owned connection.</summary>
public class NatsPublisher(TimeProvider clock, INatsConnectionProvider? provider = null)
{
    /// <summary>Checks admission after obtaining a connection and before issuing one structured publication.</summary>
    public virtual async ValueTask<PushNotSent?> PublishAsync(
        string connection, string subject, ReadOnlyMemory<byte> utf8, PushDelivery delivery,
        Func<CancellationToken, ValueTask<PushNotSent?>>? beforePublish, CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        INatsConnection? nats;
        try {
            nats = provider?.GetConnection(connection);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            throw new NatsPreSendException("nats.connection_lookup_failed");
        }
        ct.ThrowIfCancellationRequested();
        if (nats is null) {
            throw new NatsPreSendException("nats.connection_not_configured");
        }
        if (beforePublish is not null && await beforePublish(ct) is { } denied) return denied;
        ct.ThrowIfCancellationRequested();
        if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
            return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
        }

        try {
            await nats.PublishAsync(
                subject: subject,
                data: utf8,
                headers: null,
                replyTo: null,
                serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                opts: null,
                cancellationToken: ct);
            return null;
        } catch (NatsPayloadTooLargeException) {
            throw new NatsPreSendException("nats.payload_too_large");
        }
    }
}
