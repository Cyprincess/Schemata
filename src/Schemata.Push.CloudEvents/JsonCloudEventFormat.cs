using System;
using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Schemata.Push.CloudEvents;

/// <summary>Encodes a single CloudEvent in the structured JSON event format.</summary>
public sealed class JsonCloudEventFormat
{
    private static readonly JsonWriterOptions WriterOptions = new() {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Media type of the structured event envelope.</summary>
    public string MediaType => CloudEventsConstants.WireMediaTypes.Json;

    /// <summary>Validates the event and writes its attributes and data.</summary>
    public ReadOnlyMemory<byte> Encode(CloudEvent value) {
        CloudEventValidation.Validate(value);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions)) {
            writer.WriteStartObject();
            foreach (var attribute in value.AllAttributes()) {
                switch (attribute.Kind) {
                    case CloudAttributeKind.Boolean:
                        writer.WriteBoolean(attribute.Name, attribute.Canonical == "true");
                        break;
                    case CloudAttributeKind.Integer:
                        writer.WriteNumber(attribute.Name, int.Parse(attribute.Canonical, CultureInfo.InvariantCulture));
                        break;
                    default:
                        writer.WriteString(attribute.Name, attribute.Canonical);
                        break;
                }
            }

            switch (value.Data) {
                case CloudData.Json json:
                    writer.WritePropertyName("data");
                    writer.WriteRawValue(json.Utf8.Span, skipInputValidation: true);
                    break;
                case CloudData.Text text:
                    writer.WriteString("data", text.Value);
                    break;
                case CloudData.Binary binary:
                    writer.WriteBase64String("data_base64", binary.Bytes.Span);
                    break;
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenMemory;
    }
}
