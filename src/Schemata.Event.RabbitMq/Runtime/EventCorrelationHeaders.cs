using System;
using System.Collections.Generic;
using System.Text;
using Schemata.Event.Skeleton;

namespace Schemata.Event.RabbitMq.Runtime;

/// <summary>Encodes ordinal business correlation metadata and optional source snapshots in AMQP headers.</summary>
public static class EventCorrelationHeaders
{
    /// <summary>Prefix isolating business correlation entries from propagated context headers.</summary>
    public const string Prefix = "schemata-cor-";

    /// <summary>Header carrying the optional <see cref="EventSourceSnapshot.CanonicalName" />.</summary>
    public const string SourceCanonicalNameHeader = "schemata-src-name";

    /// <summary>Header carrying the <see cref="EventSourceSnapshot.Timestamp" /> when a source snapshot is attached.</summary>
    public const string SourceTimestampHeader = "schemata-src-ts";

    /// <summary>Writes business correlation entries and optional source snapshot into <paramref name="headers" />.</summary>
    public static void Write(
        IDictionary<string, object?>         headers,
        IReadOnlyDictionary<string, string>? correlation,
        EventSourceSnapshot?                 source = null
    ) {
        if (correlation is { Count: > 0 }) {
            foreach (var (key, value) in correlation) {
                headers[Prefix + key] = Encoding.UTF8.GetBytes(value);
            }
        }

        if (source is not null) {
            headers[SourceTimestampHeader] = Encoding.UTF8.GetBytes(source.Timestamp.ToString("D"));
            if (source.CanonicalName is not null) {
                headers[SourceCanonicalNameHeader] = Encoding.UTF8.GetBytes(source.CanonicalName);
            }
        }
    }

    /// <summary>Decodes correlation entries out of AMQP <paramref name="headers" />; null when absent.</summary>
    public static IReadOnlyDictionary<string, string>? Read(IDictionary<string, object?>? headers) {
        if (headers is null || headers.Count == 0) {
            return null;
        }

        Dictionary<string, string>? correlation = null;

        foreach (var (key, value) in headers) {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) {
                continue;
            }

            correlation ??= new(StringComparer.Ordinal);
            correlation[key[Prefix.Length..]] = value switch {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string text  => text,
                _            => value?.ToString() ?? string.Empty,
            };
        }

        return correlation;
    }

    /// <summary>
    ///     Reads and validates optional source snapshot headers. Returns <see langword="false" /> when
    ///     source headers are partially present or malformed.
    /// </summary>
    public static bool TryReadSource(IDictionary<string, object?>? headers, out EventSourceSnapshot? source) {
        source = null;
        if (headers is null || headers.Count == 0) {
            return true;
        }

        var hasTimestamp = headers.TryGetValue(SourceTimestampHeader, out var rawTimestamp);
        var hasName      = headers.TryGetValue(SourceCanonicalNameHeader, out var rawName);
        if (!hasTimestamp && !hasName) {
            return true;
        }

        if (!hasTimestamp || !TryDecodeString(rawTimestamp, out var tsText) || !Guid.TryParse(tsText, out var timestamp)) {
            return false;
        }

        string? canonicalName = null;
        if (hasName) {
            if (!TryDecodeString(rawName, out canonicalName)) {
                return false;
            }
        }

        source = new(canonicalName, timestamp);
        return true;
    }

    private static bool TryDecodeString(object? value, out string? text) {
        switch (value) {
            case byte[] bytes:
                text = Encoding.UTF8.GetString(bytes);
                return true;
            case string str:
                text = str;
                return true;
            default:
                text = null;
                return false;
        }
    }
}
