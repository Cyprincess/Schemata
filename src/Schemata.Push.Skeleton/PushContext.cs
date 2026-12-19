using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Resource;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Per-dispatch context flowing through the dispatch pipeline into
///     each <see cref="IPushTransport" />. The message is carried as <see cref="object" /> so one
///     context type serves every message shape; transports cast or reflect as needed.
/// </summary>
public class PushContext
{
    /// <summary>Creates a dispatch context for <paramref name="message" /> aimed at <paramref name="target" />.</summary>
    /// <param name="message">The message payload; transports interpret it.</param>
    /// <param name="target">The dispatch target transports filter on.</param>
    public PushContext(object message, PushTarget target) {
        Message = message;
        Target  = target;
    }

    /// <summary>The message payload.</summary>
    [JsonConverter(typeof(PushPayloadJsonConverter))]
    public object Message { get; }

    /// <summary>Returns the wire payload as raw binary, UTF-8 text, or UTF-8 JSON.</summary>
    /// <remarks>Binary messages are borrowed from the caller. Transports must treat them as read-only.</remarks>
    public byte[] GetPayloadBytes() => Message switch {
        byte[] bytes => bytes,
        string text => Encoding.UTF8.GetBytes(text),
        JsonElement json => Encoding.UTF8.GetBytes(json.GetRawText()),
        _ => JsonSerializer.SerializeToUtf8Bytes(Message),
    };

    /// <summary>The dispatch target.</summary>
    public PushTarget Target { get; }

    /// <summary>Caller-supplied canonical resource name carried into scheduled execution metadata.</summary>
    [ResourceReference]
    public string? Subject { get; init; }

    /// <summary>Cross-transport delivery options.</summary>
    public PushOptions Options { get; init; } = PushOptions.Default;

    /// <summary>Transport-specific metadata keyed by transport-defined names.</summary>
    public IReadOnlyDictionary<string, string?> Metadata { get; init; } = ImmutableDictionary<string, string?>.Empty;
}
