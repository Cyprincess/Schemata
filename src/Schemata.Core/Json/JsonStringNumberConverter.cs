using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Schemata.Abstractions;

namespace Schemata.Core.Json;

/// <summary>
///     JSON converter for <see langword="long" /> that serializes as a string and
///     accepts both numeric and string tokens on deserialization. Prevents precision
///     loss when 64-bit integers are consumed by JavaScript clients that cannot
///     represent the full range of <see cref="long" />.
/// </summary>
public class JsonStringNumberConverter : JsonConverter<long>
{
    private JsonStringNumberConverter() { }

    /// <summary>
    ///     Singleton instance registered by
    ///     <see cref="Features.SchemataJsonSerializerFeature" />.
    /// </summary>
    public static JsonStringNumberConverter Instance { get; } = new();

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        switch (reader.TokenType) {
            case JsonTokenType.Number:
            {
                return reader.GetInt64();
            }
            case JsonTokenType.String:
            {
                var value = reader.GetString();
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) {
                    return result;
                }

                break;
            }
        }

        // Unsupported token kinds (true, objects, null) fail with the intended conversion
        // error instead of a secondary InvalidOperationException from GetString.
        throw new JsonException(
            string.Format(
                SchemataResources.GetResourceString(SchemataResources.CONVERSION_FAILED),
                reader.TokenType == JsonTokenType.String ? reader.GetString() : reader.TokenType.ToString(),
                typeToConvert
            )
        );
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) {
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }
}
