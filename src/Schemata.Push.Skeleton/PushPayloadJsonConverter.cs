#nullable enable
using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

internal sealed class PushPayloadJsonConverter : JsonConverter<object>
{
    public PushPayloadJsonConverter() { }

    public override object Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        using var payload = JsonDocument.ParseValue(ref reader);
        var root = payload.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var kind)
            || kind.ValueKind != JsonValueKind.String || !root.TryGetProperty("value", out var value)
            || value.ValueKind != JsonValueKind.String) {
            throw new JsonException("A push payload requires a string kind and value.");
        }

        return kind.GetString() switch {
            "text" when value.GetString() is { } text => text,
            "bytes" => value.TryGetBytesFromBase64(out var bytes) ? bytes : throw new JsonException("Invalid binary push payload."),
            "json" when value.GetString() is { } json => JsonSerializer.Deserialize<JsonElement>(json),
            _ => throw new JsonException("Unknown push payload kind."),
        };
    }

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) {
        writer.WriteStartObject();
        switch (value) {
            case string text:
                writer.WriteString("kind", "text");
                writer.WriteString("value", text);
                break;
            case byte[] bytes:
                writer.WriteString("kind", "bytes");
                writer.WriteBase64String("value", bytes);
                break;
            default:
                writer.WriteString("kind", "json");
                writer.WriteString("value", JsonText(value));
                break;
        }
        writer.WriteEndObject();
    }

    private static string JsonText(object payload) => payload is JsonElement json
        ? json.GetRawText()
        : JsonSerializer.Serialize(payload);
}
