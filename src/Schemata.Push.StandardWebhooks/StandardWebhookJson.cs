using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Schemata.Push.Skeleton;

namespace Schemata.Push.StandardWebhooks;

internal sealed class StandardWebhookJson
{
    private sealed record EnvelopeDto(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp,
        [property: JsonPropertyName("data")] JsonElement Data
    );

    internal ReadOnlyMemory<byte> Encode(PushDelivery delivery) {
        if (string.IsNullOrWhiteSpace(delivery.Topic) || delivery.Topic.Any(char.IsControl)) {
            throw new StandardWebhookProtocolException("invalid-event-type");
        }

        if (delivery.OccurredAt is not { } timestamp) {
            throw new StandardWebhookProtocolException("missing-event-time");
        }

        if (!string.Equals(delivery.Content.Contract, PushConstants.Content.Json, StringComparison.Ordinal)
         || !string.Equals(delivery.Content.MediaType, PushConstants.MediaTypes.Json, StringComparison.Ordinal)) {
            throw new StandardWebhookProtocolException("invalid-event-data");
        }

        JsonElement data;
        try {
            data = JsonSerializer.Deserialize<JsonElement>(delivery.Content.Bytes.Span);
        } catch (JsonException) {
            throw new StandardWebhookProtocolException("invalid-event-data");
        }

        return JsonSerializer.SerializeToUtf8Bytes(new EnvelopeDto(delivery.Topic, timestamp, data));
    }
}
