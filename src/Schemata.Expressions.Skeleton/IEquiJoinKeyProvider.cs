using System.Collections.Generic;

namespace Schemata.Expressions.Skeleton;

/// <summary>Identifies a conjunction of equalities between dictionary member paths.</summary>
public interface IEquiJoinKeyProvider
{
    /// <summary>
    ///     Returns member-path pairs that must match whenever the predicate is true, or an empty list
    ///     if the expression cannot be indexed. The original predicate remains authoritative.
    /// </summary>
    IReadOnlyList<EquiJoinKey> GetEqualityKeys(IExpressionTree tree);
}

/// <summary>A required equality between two qualified dictionary members.</summary>
public readonly record struct EquiJoinKey(string LeftAlias, string LeftMember, string RightAlias, string RightMember);
