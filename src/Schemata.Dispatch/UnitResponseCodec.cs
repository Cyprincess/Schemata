using System.IO;
using System.Text.Json;
using Schemata.Abstractions;

namespace Schemata.Dispatch;

/// <summary>Represents a Unit response as an empty JSON object.</summary>
public static class UnitResponseCodec
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    public static JsonElement Encode() => Empty;

    public static Unit Decode(JsonElement body) {
        if (body.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Expected an empty JSON object for Unit response.");
        }

        using var properties = body.EnumerateObject();
        if (properties.MoveNext()) {
            throw new InvalidDataException("Expected an empty JSON object for Unit response.");
        }

        return Unit.Value;
    }
}
