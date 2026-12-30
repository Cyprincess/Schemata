using System;

namespace Schemata.Push.CloudEvents;

/// <summary>Closed union representing CloudEvents payload data without arbitrary CLR objects.</summary>
public abstract record CloudData
{
    private CloudData() { }

    /// <summary>No event data was supplied.</summary>
    public sealed record Missing() : CloudData;

    /// <summary>Validated UTF-8 JSON value bytes preserved verbatim (including whitespace and explicit <c>null</c>).</summary>
    public sealed record Json(ReadOnlyMemory<byte> Utf8) : CloudData;

    /// <summary>Raw binary event payload bytes.</summary>
    public sealed record Binary(ReadOnlyMemory<byte> Bytes) : CloudData;

    /// <summary>Text event payload requiring an explicit non-JSON media type.</summary>
    public sealed record Text(string Value) : CloudData;
}
