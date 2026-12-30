#nullable enable
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Schemata.Expressions.Cel.Expressions;

/// <summary>
///     Represents a CEL literal value.
/// </summary>
public sealed class CelConstant : CelNode
{
    private readonly object? _value;

    /// <summary>
    ///     Creates a literal value node. Explicitly supplied reference values keep their identity.
    /// </summary>
    public CelConstant(object? value) { _value = value; }

    private CelConstant(ImmutableArray<byte> bytes) { ParsedBytes = bytes; }

    internal ImmutableArray<byte> ParsedBytes { get; }

    internal static CelConstant FromBytes(byte[] ownedBytes) => new(ImmutableCollectionsMarshal.AsImmutableArray(ownedBytes));

    /// <summary>
    ///     Gets the literal CLR value. Parsed bytes are returned as an independent array.
    /// </summary>
    public object? Value => ParsedBytes.IsDefault ? _value : ParsedBytes.AsSpan().ToArray();
}
