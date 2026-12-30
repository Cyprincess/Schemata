using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Schemata.Push.CloudEvents;

/// <summary>Validates CloudEvents 1.0.2 core context attributes, type system values, and payload compatibility.</summary>
public static class CloudEventValidation
{
    private static readonly HashSet<string> StandardOptionalNames = new(StringComparer.Ordinal) {
        "datacontenttype",
        "dataschema",
        "subject",
        "time",
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal) {
        "specversion",
        "id",
        "source",
        "type",
        "data",
        "data_base64",
    };

    /// <summary>Validates <paramref name="value" /> completely and throws <see cref="CloudEventFormatException" /> on any violation.</summary>
    public static void Validate(CloudEvent? value) {
        if (value is null) {
            throw new CloudEventFormatException("cloudevents.null_event");
        }

        if (string.IsNullOrEmpty(value.Id) || !IsValidUnicode(value.Id)) {
            throw new CloudEventFormatException("cloudevents.invalid_id");
        }

        if (string.IsNullOrEmpty(value.Source) || !IsValidUriReference(value.Source)) {
            throw new CloudEventFormatException("cloudevents.invalid_source");
        }

        if (string.IsNullOrEmpty(value.Type) || !IsValidUnicode(value.Type)) {
            throw new CloudEventFormatException("cloudevents.invalid_type");
        }

        if (value.Attributes is null) {
            throw new CloudEventFormatException("cloudevents.invalid_attributes");
        }

        var    seen            = new HashSet<string>(StringComparer.Ordinal);
        string? dataContentType = null;

        for (var i = 0; i < value.Attributes.Count; i++) {
            var attr = value.Attributes[i];
            if (attr is null) {
                throw new CloudEventFormatException("cloudevents.invalid_attribute");
            }

            ValidateAttribute(attr);

            if (ReservedNames.Contains(attr.Name)) {
                throw new CloudEventFormatException("cloudevents.reserved_attribute");
            }

            if (!seen.Add(attr.Name)) {
                throw new CloudEventFormatException("cloudevents.duplicate_attribute");
            }

            if (string.Equals(attr.Name, "datacontenttype", StringComparison.Ordinal)) {
                dataContentType = attr.Canonical;
            }
        }

        ValidateData(value.Data, dataContentType);
    }

    /// <summary>Validates one optional or extension <see cref="CloudAttribute" /> against CloudEvents Core naming and typing rules.</summary>
    public static void ValidateAttribute(CloudAttribute attr) {
        if (attr is null || !IsValidAttributeName(attr.Name)) {
            throw new CloudEventFormatException("cloudevents.invalid_attribute_name");
        }

        if (attr.Canonical is null) {
            throw new CloudEventFormatException("cloudevents.invalid_attribute_value");
        }

        if (!Enum.IsDefined(attr.Kind)) {
            throw new CloudEventFormatException("cloudevents.invalid_attribute_kind");
        }

        switch (attr.Name) {
            case "datacontenttype":
                if (attr.Kind != CloudAttributeKind.String
                 || !IsValidUnicode(attr.Canonical)
                 || !MediaTypeHeaderValue.TryParse(attr.Canonical, out _)) {
                    throw new CloudEventFormatException("cloudevents.invalid_datacontenttype");
                }

                return;

            case "dataschema":
                if (attr.Kind != CloudAttributeKind.Uri || !IsValidAbsoluteUri(attr.Canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_dataschema");
                }

                return;

            case "subject":
                if (attr.Kind != CloudAttributeKind.String
                 || attr.Canonical.Length == 0
                 || !IsValidUnicode(attr.Canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_subject");
                }

                return;

            case "time":
                if (attr.Kind != CloudAttributeKind.Timestamp || !IsValidRfc3339Timestamp(attr.Canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_time");
                }

                return;
        }

        ValidateValueByKind(attr.Kind, attr.Canonical);
    }

    /// <summary>Returns whether <paramref name="name" /> is one of the four optional Core context attributes.</summary>
    internal static bool IsStandardOptionalAttribute(string name) => StandardOptionalNames.Contains(name);

    /// <summary>Checks lowercase ASCII <c>[a-z0-9]+</c> attribute name syntax.</summary>
    public static bool IsValidAttributeName(string? name) {
        if (string.IsNullOrEmpty(name)) {
            return false;
        }

        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) {
                return false;
            }
        }

        return true;
    }

    /// <summary>Checks valid Unicode excluding C0/C1/DEL control characters, isolated surrogates, and noncharacters.</summary>
    public static bool IsValidUnicode(string value) {
        for (var i = 0; i < value.Length; i++) {
            var ch = value[i];
            int codePoint;

            if (char.IsHighSurrogate(ch)) {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) {
                    return false;
                }

                codePoint = char.ConvertToUtf32(ch, value[i + 1]);
                i++;
            } else if (char.IsLowSurrogate(ch)) {
                return false;
            } else {
                codePoint = ch;
            }

            // Exclude C0 controls, DEL, and C1 controls.
            if (codePoint <= 0x1F || (codePoint >= 0x7F && codePoint <= 0x9F)) {
                return false;
            }

            // Exclude Unicode noncharacters (U+FDD0..U+FDEF and U+xxFFFE..U+xxFFFF across all planes).
            if ((codePoint >= 0xFDD0 && codePoint <= 0xFDEF) || (codePoint & 0xFFFF) is 0xFFFE or 0xFFFF) {
                return false;
            }
        }

        return true;
    }

    private static readonly string[] TimestampFormats = [
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd't'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd't'HH:mm:ss.FFFFFFFK",
    ];

    /// <summary>Checks RFC 3986 absolute-URI syntax using <see cref="Uri" />, requiring a scheme and excluding fragments.</summary>
    public static bool IsValidAbsoluteUri(string value) =>
        !string.IsNullOrEmpty(value)
        && !value.Any(char.IsWhiteSpace)
        && !value.Contains('#', StringComparison.Ordinal)
        && !value.Contains('\\', StringComparison.Ordinal)
        && value.IndexOf(':') is > 0 and var colon
        && Uri.CheckSchemeName(value[..colon])
        && Uri.TryCreate(value, UriKind.Absolute, out _);

    /// <summary>Checks RFC 3986 URI-reference syntax using <see cref="Uri" />.</summary>
    public static bool IsValidUriReference(string value) =>
        !string.IsNullOrEmpty(value)
        && !value.Any(char.IsWhiteSpace)
        && !value.Contains('\\', StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out _);

    /// <summary>Checks RFC 3339 timestamp syntax using <see cref="DateTimeOffset" />.</summary>
    public static bool IsValidRfc3339Timestamp(string value) {
        if (string.IsNullOrEmpty(value)) return false;
        var hasOffset = value[^1] is 'Z' or 'z' || (value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':');
        if (!hasOffset) return false;
        var normalized = value[^1] == 'z' ? string.Concat(value.AsSpan(0, value.Length - 1), "Z") : value;
        return DateTimeOffset.TryParseExact(normalized, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static void ValidateValueByKind(CloudAttributeKind kind, string canonical) {
        switch (kind) {
            case CloudAttributeKind.Boolean:
                if (canonical is not ("true" or "false")) {
                    throw new CloudEventFormatException("cloudevents.invalid_boolean");
                }

                break;

            case CloudAttributeKind.Integer:
                if (!IsCanonicalInt32(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_integer");
                }

                break;

            case CloudAttributeKind.String:
                if (!IsValidUnicode(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_string");
                }

                break;

            case CloudAttributeKind.Binary:
                if (!IsStrictBase64(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_binary");
                }

                break;

            case CloudAttributeKind.Uri:
                if (!IsValidAbsoluteUri(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_uri");
                }

                break;

            case CloudAttributeKind.UriReference:
                if (!IsValidUriReference(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_uri_reference");
                }

                break;

            case CloudAttributeKind.Timestamp:
                if (!IsValidRfc3339Timestamp(canonical)) {
                    throw new CloudEventFormatException("cloudevents.invalid_timestamp");
                }

                break;

            default:
                throw new CloudEventFormatException("cloudevents.invalid_attribute_kind");
        }
    }

    private static void ValidateData(CloudData? data, string? dataContentType) {
        if (data is null) {
            throw new CloudEventFormatException("cloudevents.invalid_data");
        }

        switch (data) {
            case CloudData.Missing:
                return;

            case CloudData.Json json:
                if (dataContentType is not null && !CloudEventWire.IsJsonMediaType(dataContentType)) {
                    throw new CloudEventFormatException("cloudevents.json_media_type_mismatch");
                }

                ValidateUtf8JsonValue(json.Utf8.Span);
                return;

            case CloudData.Text text:
                if (text.Value is null) {
                    throw new CloudEventFormatException("cloudevents.invalid_text_data");
                }

                if (string.IsNullOrEmpty(dataContentType) || CloudEventWire.IsJsonMediaType(dataContentType)) {
                    throw new CloudEventFormatException("cloudevents.text_requires_non_json_media_type");
                }

                CloudEventWire.ValidateText(text.Value, dataContentType);
                return;

            case CloudData.Binary:
                return;

            default:
                throw new CloudEventFormatException("cloudevents.invalid_data");
        }
    }

    internal static void ValidateUtf8JsonValue(ReadOnlySpan<byte> utf8) {
        if (utf8.IsEmpty) {
            throw new CloudEventFormatException("cloudevents.invalid_json_data");
        }

        try {
            CloudEventWire.ValidateUtf8(utf8);
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read()) {
                throw new CloudEventFormatException("cloudevents.invalid_json_data");
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) {
                reader.Skip();
            }

            if (reader.Read()) {
                throw new CloudEventFormatException("cloudevents.invalid_json_data");
            }
        } catch (Exception ex) when (ex is JsonException or DecoderFallbackException) {
            throw new CloudEventFormatException("cloudevents.invalid_json_data");
        }
    }

    private static bool IsCanonicalInt32(string value) {
        if (value.Length == 0 || value[0] == '+' || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])) {
            return false;
        }

        var start = value[0] == '-' ? 1 : 0;
        if (start >= value.Length || (value[start] == '0' && start + 1 < value.Length)) {
            return false;
        }

        for (var i = start; i < value.Length; i++) {
            if (value[i] < '0' || value[i] > '9') {
                return false;
            }
        }

        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    private static bool IsStrictBase64(string value) =>
        !value.AsSpan().ContainsAny(" \t\r\n") && Base64.IsValid(value);
}
