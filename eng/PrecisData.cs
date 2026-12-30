#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Schemata.Tools;

internal static class PrecisData
{
    public static List<Range<PrecisProperty>> ParseProperties(string source) {
        XNamespace ns = "http://www.iana.org/assignments";
        var document = XDocument.Parse(source, LoadOptions.SetLineInfo);
        var result = new List<Range<PrecisProperty>>();
        foreach (var record in document.Descendants(ns + "record")) {
            var property = record.Element(ns + "property")?.Value switch {
                "PVALID" => PrecisProperty.Valid,
                "CONTEXTO" => PrecisProperty.ContextO,
                "CONTEXTJ" => PrecisProperty.ContextJ,
                _ => PrecisProperty.Disallowed,
            };
            if (property == PrecisProperty.Disallowed) {
                continue;
            }

            var line = ((IXmlLineInfo)record).LineNumber;
            if (record.Element(ns + "codepoint") is not { HasElements: false, Value: var codepoint }
                || string.IsNullOrWhiteSpace(codepoint)) {
                throw new InvalidDataException($"PRECIS {property} record at line {line} requires a codepoint value.");
            }

            try {
                var (start, end) = ParseRange(codepoint);
                if (start < 0 || end < start || end > 0x10FFFF) {
                    throw new InvalidDataException($"Invalid PRECIS codepoint range '{codepoint}' at line {line}.");
                }
                result.Add(new(start, end, property));
            } catch (Exception ex) when (ex is FormatException or OverflowException) {
                throw new InvalidDataException($"Invalid PRECIS codepoint range '{codepoint}' at line {line}.", ex);
            }
        }

        return result;
    }

    public static (int Start, int End) ParseRange(string value) {
        var separator = value.IndexOf('-');
        if (separator >= 0) {
            return (ParseHex(value[..separator]), ParseHex(value[(separator + 1)..]));
        }

        separator = value.IndexOf("..", StringComparison.Ordinal);
        if (separator >= 0) {
            return (ParseHex(value[..separator]), ParseHex(value[(separator + 2)..]));
        }

        var point = ParseHex(value);
        return (point, point);
    }

    public static int ParseHex(string value) => int.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}

internal enum PrecisProperty { Disallowed, Valid, ContextO, ContextJ }

internal readonly record struct Range<T>(int Start, int End, T Value);
