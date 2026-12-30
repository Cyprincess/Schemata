using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Schemata.Push.CloudEvents.Http;

/// <summary>Builds a structured or binary CloudEvents HTTP POST.</summary>
public sealed class HttpCloudEventRequest(JsonCloudEventFormat format)
{
    /// <summary>Creates one HTTP request for the given event and authorized address.</summary>
    public HttpRequestMessage Create(CloudEventsHttpDestination target, CloudEvent value) {
        if (!CloudEventsHttpDestination.IsValidAddress(target.Address)) {
            throw new CloudEventFormatException("cloudevents.invalid_destination");
        }

        return target.Mode switch {
            CloudEventMode.Binary     => CreateBinary(target.Address, value),
            CloudEventMode.Structured => CreateStructured(target.Address, value),
            _                         => throw new CloudEventFormatException("cloudevents.invalid_mode"),
        };
    }

    private static string EncodeHeader(string canonical) {
        var wire = new StringBuilder(canonical.Length);
        foreach (var b in Encoding.UTF8.GetBytes(canonical)) {
            if (b is >= 0x21 and <= 0x7e and not (0x22 or 0x25)) {
                wire.Append((char)b);
            } else {
                wire.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return wire.ToString();
    }

    private static HttpRequestMessage CreateBinary(Uri address, CloudEvent value) {
        var (bytes, mediaType) = CloudEventWire.BinaryData(value);
        MediaTypeHeaderValue? parsedMediaType = null;
        if (mediaType is not null) {
            if (!MediaTypeHeaderValue.TryParse(mediaType, out parsedMediaType) || parsedMediaType.MediaType is not { } essence) {
                throw new CloudEventFormatException("cloudevents.invalid_datacontenttype");
            }
            if (essence.StartsWith("application/cloudevents", StringComparison.OrdinalIgnoreCase)) {
                throw new CloudEventFormatException("cloudevents.ambiguous_binary_media_type");
            }
        }

        var request = new HttpRequestMessage(HttpMethod.Post, address);
        try {
            foreach (var attribute in value.AllAttributes()) {
                if (attribute.Name != "datacontenttype") {
                    request.Headers.TryAddWithoutValidation("ce-" + attribute.Name, EncodeHeader(attribute.Canonical));
                }
            }
            if (bytes.HasValue || parsedMediaType is not null) {
                var content = new ReadOnlyMemoryContent(bytes ?? ReadOnlyMemory<byte>.Empty);
                content.Headers.ContentType = parsedMediaType;
                request.Content = content;
            }
            return request;
        } catch {
            request.Dispose();
            throw;
        }
    }

    private HttpRequestMessage CreateStructured(Uri address, CloudEvent value) {
        var content = new ReadOnlyMemoryContent(format.Encode(value));
        content.Headers.ContentType = new MediaTypeHeaderValue(format.MediaType);
        return new HttpRequestMessage(HttpMethod.Post, address) { Content = content };
    }
}
