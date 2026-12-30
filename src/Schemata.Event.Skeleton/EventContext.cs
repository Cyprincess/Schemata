using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Immutable per-dispatch context carrying the event, stable contract name, event identity,
///     business correlation metadata, optional source snapshot, and lazy payload representation.
/// </summary>
public sealed class EventContext
{
    private static readonly IReadOnlyDictionary<string, string> EmptyCorrelation =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    private readonly Func<ReadOnlyMemory<byte>> _payload;
    private          ReadOnlyMemory<byte>       _cachedPayload;
    private          bool                       _hasPayload;

    /// <summary>Initializes an immutable <see cref="EventContext" />.</summary>
    /// <param name="event">The event instance, or <see langword="null" /> only for a rejected delivery without a decoded event.</param>
    /// <param name="eventType">The registered stable event name, or <see langword="null" /> for an unnamed local static event.</param>
    /// <param name="eventId">Unique identifier for this event publication, or <see langword="null" /> only for a rejected delivery without an identity.</param>
    /// <param name="correlation">Ordinal business correlation metadata traveling with the event.</param>
    /// <param name="source">Optional optimistic snapshot captured from an originating business entity.</param>
    /// <param name="payload">Delegate supplying the UTF-8 payload bytes on first read.</param>
    public EventContext(
        IEvent?                              @event,
        string?                              eventType,
        string?                              eventId,
        IReadOnlyDictionary<string, string>? correlation,
        EventSourceSnapshot?                 source,
        Func<ReadOnlyMemory<byte>>           payload
    ) {
        ArgumentNullException.ThrowIfNull(payload);

        Event       = @event;
        EventType   = eventType;
        EventId     = eventId;
        Correlation = correlation is { Count: > 0 } ? correlation : EmptyCorrelation;
        Source      = source;
        _payload    = payload;
    }

    /// <summary>The dispatched event instance, or <see langword="null" /> for an undecodable rejected delivery.</summary>
    public IEvent? Event { get; }

    /// <summary>Stable wire-format event name when registered, or <see langword="null" /> for an unnamed local static event.</summary>
    public string? EventType { get; }

    /// <summary>Unique identity generated per publication (or supplied by the broker message).</summary>
    public string? EventId { get; }

    /// <summary>Business correlation metadata supplied by the publisher with ordinal key lookup.</summary>
    public IReadOnlyDictionary<string, string> Correlation { get; }

    /// <summary>Optional optimistic snapshot captured from the originating source entity.</summary>
    public EventSourceSnapshot? Source { get; }

    /// <summary>
    ///     Returns the UTF-8 payload bytes for this event, invoking the underlying serializer or
    ///     reader at most once and caching the result for the lifetime of this context.
    /// </summary>
    public ReadOnlyMemory<byte> GetPayload() {
        if (!_hasPayload) {
            _cachedPayload = _payload();
            _hasPayload    = true;
        }

        return _cachedPayload;
    }
}
