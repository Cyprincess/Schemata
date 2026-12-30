using System;
using System.Net.Http.Headers;
using System.Text;

namespace Schemata.Push.CloudEvents;

/// <summary>Shared payload media-type and binary-mode projection helpers for CloudEvents bindings.</summary>
public static class CloudEventWire
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    ///     Returns the wire body bytes and effective media type for binary content mode. A
    ///     <see langword="null" /> <c>Bytes</c> value indicates <see cref="CloudData.Missing" />.
    /// </summary>
    public static (ReadOnlyMemory<byte>? Bytes, string? MediaType) BinaryData(CloudEvent value) {
        CloudEventValidation.Validate(value);

        var declared = value.FindAttribute("datacontenttype")?.Canonical;
        return value.Data switch {
            CloudData.Missing       => ((ReadOnlyMemory<byte>?)null, declared),
            CloudData.Json json     => ((ReadOnlyMemory<byte>?)json.Utf8, declared ?? "application/json"),
            CloudData.Binary binary => ((ReadOnlyMemory<byte>?)binary.Bytes, declared),
            CloudData.Text text     => ((ReadOnlyMemory<byte>?)ResolveStrictEncoding(declared).GetBytes(text.Value), declared),
            _                       => throw new CloudEventFormatException("cloudevents.invalid_data"),
        };
    }

    /// <summary>Checks for a <c>json</c> subtype or <c>+json</c> subtype suffix, ignoring case and media type parameters.</summary>
    public static bool IsJsonMediaType(string? mediaType) =>
        MediaTypeHeaderValue.TryParse(mediaType, out var parsed) && IsJsonMediaType(parsed);

    internal static bool IsJsonMediaType(MediaTypeHeaderValue mediaType) {
        if (mediaType.MediaType is not { } essence) {
            return false;
        }
        var subtype = essence.AsSpan(essence.IndexOf('/') + 1);
        return subtype.Equals("json", StringComparison.OrdinalIgnoreCase)
            || subtype.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    internal static void ValidateUtf8(ReadOnlySpan<byte> bytes) => StrictUtf8.GetCharCount(bytes);

    internal static string DecodeTextBytes(ReadOnlySpan<byte> bytes, MediaTypeHeaderValue mediaType) {
        try {
            return ResolveCharset(mediaType.CharSet).GetString(bytes);
        } catch (DecoderFallbackException) {
            throw new CloudEventFormatException("cloudevents.invalid_text_data");
        }
    }

    internal static void ValidateText(string text, string mediaType) {
        try {
            _ = ResolveStrictEncoding(mediaType).GetByteCount(text);
        } catch (EncoderFallbackException) {
            throw new CloudEventFormatException("cloudevents.unencodable_text");
        }
    }

    private static Encoding ResolveStrictEncoding(string? mediaType) =>
        ResolveCharset(MediaTypeHeaderValue.TryParse(mediaType, out var parsed) ? parsed.CharSet : null);

    private static Encoding ResolveCharset(string? charset) {
        if (string.IsNullOrWhiteSpace(charset)) {
            return StrictUtf8;
        }

        charset = charset.Trim().Trim('"');
        if (string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase)
         || string.Equals(charset, "utf8", StringComparison.OrdinalIgnoreCase)) {
            return StrictUtf8;
        }

        try {
            return Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        } catch (ArgumentException) {
            throw new CloudEventFormatException("cloudevents.unsupported_charset");
        }
    }
}
