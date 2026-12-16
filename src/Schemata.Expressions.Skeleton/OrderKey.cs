using System.Collections.Generic;

namespace Schemata.Expressions.Skeleton;

/// <summary>
///     A parsed order-by segment: the member path to sort on and its direction.
/// </summary>
/// <param name="Path">The member path segments, in wire format.</param>
/// <param name="Descending">Whether the segment sorts in descending order.</param>
public sealed record OrderKey(IReadOnlyList<string> Path, bool Descending)
{
    /// <summary>A single segment always names a field, even when it matches the row alias.</summary>
    public int FieldOffset(string? contextAlias) => Path.Count > 1 && Path[0] == contextAlias ? 1 : 0;
}
