using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Closed, versioned push content payload carrying an explicit contract key, media type, and
///     immutable bytes.
/// </summary>
/// <param name="Contract">The stable registered content contract name (for example <c>push.json.v1</c>).</param>
/// <param name="MediaType">The explicit media type describing <paramref name="Bytes" />.</param>
/// <param name="Bytes">The read-only payload bytes serialized as Base64 on JSON boundaries.</param>
public sealed record PushContent(
    string                                                             Contract,
    string                                                             MediaType,
    [property: JsonConverter(typeof(ReadOnlyMemoryByteJsonConverter))]
    ReadOnlyMemory<byte>                                               Bytes
)
{
    /// <summary>Creates a frozen <see cref="PushContent" /> by copying <paramref name="bytes" /> once.</summary>
    public static PushContent FromBytes(string contract, string mediaType, ReadOnlySpan<byte> bytes) {
        return new(contract, mediaType, bytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : bytes.ToArray());
    }
}

/// <summary>Serializes <see cref="ReadOnlyMemory{T}" /> of <see cref="byte" /> as Base64 strings.</summary>
public sealed class ReadOnlyMemoryByteJsonConverter : JsonConverter<ReadOnlyMemory<byte>>
{
    public override ReadOnlyMemory<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        if (reader.TokenType != JsonTokenType.String) {
            throw new JsonException("Push content bytes must be encoded as a Base64 JSON string.");
        }

        var bytes = reader.GetBytesFromBase64();
        return bytes.Length == 0 ? ReadOnlyMemory<byte>.Empty : bytes;
    }

    public override void Write(Utf8JsonWriter writer, ReadOnlyMemory<byte> value, JsonSerializerOptions options) {
        writer.WriteBase64StringValue(value.Span);
    }
}
