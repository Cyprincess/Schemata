using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http.Headers;
using Schemata.Push.Skeleton;

namespace Schemata.Push.CloudEvents;

/// <summary>Maps one resolved Push delivery to CloudEvents context and data.</summary>
public class CloudEventProjection
{
    /// <summary>Maps the effective payload and business context. Overrides can supply missing source or type and customize event data and extensions.</summary>
    public virtual CloudEvent Project(PushDelivery delivery) {
        var notificationId = Require(delivery.NotificationId, "cloudevents.missing_id");
        var source = Require(delivery.Source, "cloudevents.missing_source");
        var eventType = Require(delivery.Topic, "cloudevents.missing_type");
        var content = delivery.Content;
        if (!MediaTypeHeaderValue.TryParse(content.MediaType, out var mediaType) || mediaType.MediaType is not { } essence) {
            throw new CloudEventFormatException("cloudevents.invalid_datacontenttype");
        }

        var attributes = new List<CloudAttribute>(3) { new("datacontenttype", CloudAttributeKind.String, content.MediaType) };
        if (delivery.Subject is { } subject) {
            attributes.Add(new("subject", CloudAttributeKind.String, subject));
        }
        if (delivery.OccurredAt is { } time) {
            attributes.Add(new("time", CloudAttributeKind.Timestamp, FormatTime(time)));
        }

        CloudData data = CloudEventWire.IsJsonMediaType(mediaType)
            ? new CloudData.Json(content.Bytes)
            : essence.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                ? new CloudData.Text(CloudEventWire.DecodeTextBytes(content.Bytes.Span, mediaType))
                : new CloudData.Binary(content.Bytes);
        return new(notificationId, source, eventType, attributes, data);
    }

    internal static string FormatTime(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static string Require(string? value, string reason) =>
        string.IsNullOrWhiteSpace(value) ? throw new CloudEventFormatException(reason) : value;
}
