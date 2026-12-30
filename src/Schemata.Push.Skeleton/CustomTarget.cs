using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>Targets transports that recognize <paramref name="CustomKind" />, passing opaque parameters.</summary>
/// <param name="CustomKind">The custom dispatch kind a transport matches on.</param>
/// <param name="Params">Transport-specific parameters.</param>
public sealed record CustomTarget(
    string CustomKind,
    [property: JsonConverter(typeof(CustomTargetParamsConverter))] IReadOnlyDictionary<string, string?> Params
) : PushTarget;

internal sealed class CustomTargetParamsConverter : JsonConverter<IReadOnlyDictionary<string, string?>>
{
    public override IReadOnlyDictionary<string, string?> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) {
            throw new JsonException("Push target parameters must be an object.");
        }

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject()) {
            if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
             || !result.TryAdd(property.Name, property.Value.GetString())) {
                throw new JsonException("Push target parameters must have unique keys and string or null values.");
            }
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string?> value, JsonSerializerOptions options) {
        writer.WriteStartObject();
        foreach (var (key, item) in value) {
            writer.WriteString(key, item);
        }
        writer.WriteEndObject();
    }
}